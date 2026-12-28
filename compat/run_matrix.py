#!/usr/bin/env python3
"""
VKS × Vaultwarden compatibility matrix runner.

For every new Vaultwarden release (Docker Hub), this script:
  1. starts a throwaway Vaultwarden instance (TLS self-signed, sqlite on tmpfs);
  2. drives the *bundled web vault* with a headless Chromium to create user + org +
     item with custom fields (this is the part that defines the cipher key format,
     so it must be the real client, not our own crypto);
  3. inspects ciphers.key in the instance sqlite;
  4. runs the VKS image against it (SYNC__DRYRUN) and counts decryption failures;
  5. records the verdict in state.json and regenerates report.html.

Only untested versions are exercised, so a weekly run costs ~90s per new release.

Usage:
  run_matrix.py                  # test releases not in state yet (max --max-new)
  run_matrix.py --versions 1.37.5 1.37.6
  run_matrix.py --check          # only report pending versions (no test)
Env:
  VKS_IMAGE      image under test (default: the tag pinned in fleet-manifests)
  VKS_WORKDIR    scratch dir (default: <repo>/work)
"""

import argparse
import base64
import fcntl
import hashlib
import json
import os
import random
import re
import shutil
import socket
import subprocess
import sys
import time
import urllib.parse
import urllib.request
import uuid
from pathlib import Path

ROOT = Path(__file__).resolve().parent
WORK = Path(os.environ.get("VKS_WORKDIR", ROOT / "work"))
STATE = ROOT / "state.json"
REPORT = Path.home() / ".television/artifacts/vks-compat/report.html"
BROWSER_BIN = os.environ.get("BROWSER_BIN") or shutil.which("helium") or shutil.which("google-chrome") or shutil.which("chromium")
CONTAINER_RUNTIME = os.environ.get("CONTAINER_RUNTIME") or ("podman" if shutil.which("podman") else "docker")
KUBE_CONTEXT = os.environ.get("KUBE_CONTEXT", "")
KUBECTL = shutil.which("kubectl") or "kubectl"
SCHEMA = 2
VKS_REGISTRY = os.environ.get("VKS_REGISTRY", "ghcr.io")
VKS_REPO = os.environ.get("VKS_REPO", "antoniolago/vaultwarden-kubernetes-secrets")
# Only a fallback for when the registry tag listing is unreachable: the real default is the
# newest published release, resolved by `vks_releases()`.
DEFAULT_VKS_IMAGE = f"{VKS_REGISTRY}/{VKS_REPO}:latest"
MASTER_PW = "CompatLab2026!Key#42"
LAB_EMAIL_DOMAIN = "lag0.local"
LAB_LOCALE = "pt-BR"  # pinned so the web vault UI labels are stable
TARGET_NAMESPACE_PREFIX = "compat-ns"  # per-version namespace: keeps parallel runs isolated
# Vaultwarden 1.38 rejects logins that advertise a client older than 2026.10.1 (2026.10.2 for
# desktop device types), so every harness request must announce a current client.
CLIENT_VERSION = "2026.11.0"


# ----------------------------------------------------------------------------- helpers

def sh(cmd, **kw):
    return subprocess.run(cmd, capture_output=True, text=True, **kw)


def free_port():
    s = socket.socket()
    s.bind(("127.0.0.1", 0))
    p = s.getsockname()[1]
    s.close()
    return p


def dockerhub_versions(limit=100):
    url = ("https://hub.docker.com/v2/repositories/vaultwarden/server/tags"
           f"?page_size={limit}&ordering=last_updated")
    with urllib.request.urlopen(url, timeout=30) as r:
        data = json.load(r)
    out = []
    for t in data.get("results", []):
        name = t["name"]
        if not re.fullmatch(r"\d+\.\d+\.\d+", name):
            continue
        out.append(name)
    return out


def semver_key(v):
    return tuple(int(x) for x in v.split("."))


def cell_key(vw_version, vks_version):
    return f"{vw_version}|{vks_version}"


def image_version(image):
    """Cell label for an image reference.

    The repository's own release refs keep the tag (`ghcr.io/x/y:2.2.1` -> `2.2.1`), as do
    non-release tags (`pr-...`). A different image that reuses a semver tag (local build,
    third-party registry) gets `pin-<tag>` so it never shares a cached cell with the release.
    """
    leaf = image.rsplit("/", 1)[-1]
    tag = leaf.split(":", 1)[1] if ":" in leaf else leaf
    if image == vks_image_ref(tag) or not re.fullmatch(r"\d+\.\d+\.\d+", tag):
        return tag
    return f"pin-{tag}"


def vks_image_ref(version):
    return f"{VKS_REGISTRY}/{VKS_REPO}:{version}"


def ghcr_tags(repo=VKS_REPO, registry=VKS_REGISTRY):
    """Every tag of the image, through the registry API (the package is public)."""
    token_url = f"https://{registry}/token?scope=repository:{repo}:pull&service={registry}"
    with urllib.request.urlopen(token_url, timeout=30) as r:
        token = json.load(r)["token"]
    req = urllib.request.Request(f"https://{registry}/v2/{repo}/tags/list?n=1000",
                                 headers={"Authorization": f"Bearer {token}"})
    with urllib.request.urlopen(req, timeout=30) as r:
        return json.load(r).get("tags") or []


def vks_releases(min_version):
    """Published VKS releases, newest first."""
    tags = [t for t in ghcr_tags() if re.fullmatch(r"\d+\.\d+\.\d+", t)]
    tags = [t for t in tags if semver_key(t) >= semver_key(min_version)]
    return sorted(tags, key=semver_key, reverse=True)


def latest_vaultwarden(min_version):
    versions = [v for v in dockerhub_versions() if semver_key(v) >= semver_key(min_version)]
    return max(versions, key=semver_key) if versions else None


def load_state():
    state = json.loads(STATE.read_text()) if STATE.exists() else {}
    return migrate_state(state)


def migrate_state(state):
    """v1 keyed results by Vaultwarden version only; v2 keys every verdict by (VW, VKS)."""
    state.setdefault("errors", {})
    state.setdefault("cells", {})
    if state.get("schema") != SCHEMA:
        for vw, rec in state.pop("tested", {}).items():
            state["cells"][cell_key(vw, image_version(rec.get("vks_image", "")))] = rec
        errors = {}
        for key, rec in state["errors"].items():
            errors[cell_key(rec.get("version", key), image_version(rec.get("vks_image", "")))] = rec
        state["errors"] = errors
        state["schema"] = SCHEMA
    return state


def save_state(state):
    STATE.write_text(json.dumps(state, indent=2, sort_keys=True) + "\n")


def ensure_cert():
    """Create the lab TLS pair once, even when several workers start at the same time."""
    cert, key = WORK / "cert.pem", WORK / "key.pem"
    if cert.exists() and key.exists():
        return cert, key

    WORK.mkdir(parents=True, exist_ok=True)
    with open(WORK / "cert.lock", "w") as lock:
        fcntl.flock(lock, fcntl.LOCK_EX)  # only one worker generates the pair
        if cert.exists() and key.exists():
            return cert, key
        tmp_cert, tmp_key = WORK / "cert.pem.tmp", WORK / "key.pem.tmp"
        sh(["openssl", "req", "-x509", "-newkey", "rsa:2048", "-keyout", str(tmp_key),
            "-out", str(tmp_cert), "-days", "30", "-nodes", "-subj", "/CN=127.0.0.1",
            "-addext", "subjectAltName=DNS:localhost,IP:127.0.0.1"])
        # Atomic swap: a worker never mounts a half-written file.
        os.replace(tmp_cert, cert)
        os.replace(tmp_key, key)
    return cert, key


# ----------------------------------------------------------------------------- CDP

class Tab:
    def __init__(self, ws_url):
        import websocket  # websocket-client
        self.ws = websocket.create_connection(ws_url, timeout=60, max_size=200 * 1024 * 1024)
        self.id = 0
        self.send("Page.enable")
        self.send("Runtime.enable")

    def send(self, method, **params):
        self.id += 1
        self.ws.send(json.dumps({"id": self.id, "method": method, "params": params}))
        while True:
            msg = json.loads(self.ws.recv())
            if msg.get("id") == self.id:
                if "error" in msg:
                    raise RuntimeError(f"{method}: {msg['error']}")
                return msg.get("result", {})

    def js(self, expr):
        r = self.send("Runtime.evaluate", expression=expr, returnByValue=True, userGesture=True)
        if r.get("exceptionDetails"):
            raise RuntimeError(str(r["exceptionDetails"])[:400])
        return r.get("result", {}).get("value")

    def goto(self, url, wait=5):
        self.send("Page.navigate", url=url)
        t0 = time.time()
        while time.time() - t0 < 40:
            try:
                if self.js("document.readyState") == "complete":
                    break
            except Exception:
                pass
            time.sleep(0.3)
        time.sleep(wait)

    def close(self):
        try:
            self.ws.close()
        except Exception:
            pass


class Browser:
    """Private headless Chromium (helium) on its own debug port + profile."""

    def __init__(self):
        self.port = free_port()
        self.profile = WORK / f"chrome-{self.port}"
        self.proc = subprocess.Popen(
            [BROWSER_BIN, "--headless=new", f"--remote-debugging-port={self.port}",
             "--remote-allow-origins=*", "--ignore-certificate-errors", "--no-proxy-server",
             f"--user-data-dir={self.profile}", "--no-first-run", "--no-default-browser-check",
             "--disable-gpu", "--disable-dev-shm-usage", "about:blank"],
            stdout=subprocess.DEVNULL, stderr=subprocess.DEVNULL)
        for _ in range(60):
            try:
                urllib.request.urlopen(f"http://127.0.0.1:{self.port}/json/version", timeout=1)
                break
            except Exception:
                time.sleep(0.3)

    def tab(self):
        tabs = json.loads(urllib.request.urlopen(f"http://127.0.0.1:{self.port}/json", timeout=10).read())
        page = [t for t in tabs if t["type"] == "page"][0]
        t = Tab(page["webSocketDebuggerUrl"])
        t.send("Security.setIgnoreCertificateErrors", ignore=True)
        # The web vault follows the browser language; pin it so the PT-BR labels below always match.
        try:
            t.send("Emulation.setLocaleOverride", locale=LAB_LOCALE)
            t.send("Network.enable")
            t.send("Network.setExtraHTTPHeaders", headers={"Accept-Language": f"{LAB_LOCALE},pt;q=0.9"})
        except Exception:
            pass
        t.send("Page.addScriptToEvaluateOnNewDocument",
               source="try { localStorage.setItem('locale', '%s'); } catch (e) {}" % LAB_LOCALE)
        return t

    def close(self):
        self.proc.terminate()
        try:
            self.proc.wait(timeout=10)
        except subprocess.TimeoutExpired:
            self.proc.kill()
        shutil.rmtree(self.profile, ignore_errors=True)


def click_text(t, text, selector="button,a", timeout=15):
    """Click the last visible element whose trimmed text is one of `text` (str or sequence).

    The web vault renders in the browser language, so every label is passed with its English
    and Portuguese spelling: a runner whose Chrome ignores the locale override still works.
    """
    labels = [text] if isinstance(text, str) else list(text)
    deadline = time.time() + timeout
    while time.time() < deadline:
        r = t.js("""(() => {const labels=%s;
          const bs=[...document.querySelectorAll(%s)]
            .filter(e=>e.offsetWidth && !e.disabled && labels.includes(e.innerText.trim()));
          if(!bs.length) return 'none'; bs[bs.length-1].click(); return 'ok';})()"""
                 % (json.dumps(labels), json.dumps(selector)))
        if r == "ok":
            return True
        time.sleep(0.5)
    return False


def fill(t, sel, value):
    return t.js("""(() => {const el=document.querySelector(%s); if(!el) return 'missing';
      const proto=el.tagName==='TEXTAREA'?window.HTMLTextAreaElement.prototype:window.HTMLInputElement.prototype;
      const s=Object.getOwnPropertyDescriptor(proto,'value').set; s.call(el,%s);
      el.dispatchEvent(new Event('input',{bubbles:true})); el.dispatchEvent(new Event('change',{bubbles:true}));
      el.dispatchEvent(new Event('blur',{bubbles:true})); return el.value;})()"""
               % (json.dumps(sel), json.dumps(value)))


def fill_last_empty_field(t, value):
    return t.js("""(() => {const els=[...document.querySelectorAll('input')]
        .filter(i=>i.offsetWidth && i.id.startsWith('bit-form-field') && i.value==='');
      const el=els[els.length-1]; if(!el) return 'missing';
      const s=Object.getOwnPropertyDescriptor(window.HTMLInputElement.prototype,'value').set; s.call(el,%s);
      el.dispatchEvent(new Event('input',{bubbles:true})); el.dispatchEvent(new Event('change',{bubbles:true}));
      el.dispatchEvent(new Event('blur',{bubbles:true})); return el.value;})()""" % json.dumps(value))


def dismiss_overlays(t, texts=("Adicionar mais tarde", "Add later", "Pular", "Skip",
                                "Ir para o aplicativo web", "Go to web app", "Close", "Fechar")):
    for text in texts:
        for _ in range(2):
            if click_text(t, text, "button,a", timeout=2):
                time.sleep(1.5)


# ----------------------------------------------------------------------------- web vault flow

def seed_via_webvault(base, email, org, item, fields):
    """Create user+org+item using the image's own web vault. Returns item name."""
    b = Browser()
    try:
        t = b.tab()
        t.goto(f"{base}/#/signup", wait=4)
        m = re.search(r"\b(20\d\d\.\d+\.\d+)\b", t.js("document.body.innerText") or "")
        webvault = m.group(1) if m else None

        if not t.js("!!document.querySelector('#register-start_form_input_email')"):
            click_text(t, ("Criar conta", "Create account"), "a,button")
            time.sleep(2)
        if not t.js("!!document.querySelector('#register-start_form_input_email')"):
            raise RuntimeError("signup form not found (web vault layout changed?)")

        fill(t, "#register-start_form_input_email", email)
        fill(t, "#register-start_form_input_name", "Compat Lab")
        click_text(t, ("Continuar", "Continue"))
        for _ in range(10):
            if "finish-signup" in (t.js("location.href") or ""):
                break
            time.sleep(1)
        if "finish-signup" not in (t.js("location.href") or ""):
            # fallback: pressing Enter in the e-mail field usually submits the form
            t.js("""(() => {const el=document.querySelector('#register-start_form_input_email');
                if(!el) return 0;
                for (const type of ['keydown','keypress','keyup'])
                  el.dispatchEvent(new KeyboardEvent(type,{key:'Enter',code:'Enter',keyCode:13,which:13,bubbles:true}));
                return 1;})()""")
            time.sleep(3)

        if "finish-signup" not in (t.js("location.href") or ""):
            buttons = t.js("JSON.stringify([...document.querySelectorAll('button,a')]"
                           ".filter(e=>e.offsetWidth).map(e=>e.innerText.trim()).filter(Boolean).slice(0,15))")
            body = (t.js("document.body.innerText") or "")[:200].replace("\n", " ")
            raise RuntimeError(f"unexpected signup step: {t.js('location.href')} | buttons={buttons}"
                               f" | text={body!r}")
        fill(t, "#input-password-form_new-password", MASTER_PW)
        fill(t, "#input-password-form_new-password-confirm", MASTER_PW)
        t.js("""(() => {const c=document.querySelector('#input-password-form_check-for-breaches');
          if(c&&c.checked) c.click(); return 1;})()""")
        time.sleep(1)
        click_text(t, ("Criar conta", "Create account"))
        time.sleep(6)

        dismiss_overlays(t)

        # organization
        t.goto(f"{base}/#/vault", wait=4)
        dismiss_overlays(t)
        if not click_text(t, ("Nova organização", "New organization"), "a,button", timeout=6):
            # sidebar may be collapsed: go straight to the route
            t.goto(f"{base}/#/create-organization", wait=4)
        time.sleep(4)
        if not t.js("!!document.querySelector('#bit-form-field-5')"):
            raise RuntimeError("organization form did not open: " + (t.js("location.href") or ""))
        print("   org form:", t.js("JSON.stringify([...document.querySelectorAll('input')]"
                                   ".filter(i=>i.offsetWidth).map(i=>({id:i.id,type:i.type,val:i.value})))"), flush=True)
        t.js("""(() => {
          const set=(el,v)=>{const s=Object.getOwnPropertyDescriptor(window.HTMLInputElement.prototype,'value').set;
            s.call(el,v); el.dispatchEvent(new Event('input',{bubbles:true})); el.dispatchEvent(new Event('change',{bubbles:true}));};
          const byId=(id)=>document.querySelector('#'+id);
          if(byId('bit-form-field-5')) set(byId('bit-form-field-5'),%s);
          else {const txt=[...document.querySelectorAll('input')].filter(i=>i.offsetWidth&&i.type==='text'); if(txt[0]) set(txt[0],%s);}
          if(byId('bit-form-field-6')) set(byId('bit-form-field-6'),%s);
          else {const mail=[...document.querySelectorAll('input')].filter(i=>i.offsetWidth&&i.type==='email'); if(mail[0]) set(mail[0],%s);}
          return 1;})()"""
              % (json.dumps(org), json.dumps(org), json.dumps(email), json.dumps(email)))
        time.sleep(1)

        for _ in range(30):
            disabled = t.js("""(() => {const b=[...document.querySelectorAll('button')]
                .find(e=>['Enviar','Submit'].includes(e.innerText.trim()) && e.offsetWidth);
                return b ? b.disabled : null;})()""")
            if disabled is False:
                break
            time.sleep(0.5)
        click_text(t, ("Enviar", "Submit"))

        deadline = time.time() + 40
        while time.time() < deadline and "organizations/" not in (t.js("location.href") or ""):
            time.sleep(0.5)
        if "organizations/" not in (t.js("location.href") or ""):
            raise RuntimeError("organization not created: " + (t.js("location.href") or "")
                               + " | " + (t.js("document.body.innerText") or "")[:300].replace("\n", " "))

        # item: new UI uses "Adicionar" (Add), older uses "Criar" (Create)
        if not click_text(t, ("Adicionar", "Add"), "button") and not click_text(t, ("Criar", "Create"), "button,a"):
            raise RuntimeError("add-item button not found")
        time.sleep(2)
        if not click_text(t, ("Credencial", "Login"), "button,[role=menuitem]"):
            raise RuntimeError("'Credencial' menu entry not found")
        time.sleep(4)
        if not t.js("!!document.querySelector('#bit-form-field-7')"):
            raise RuntimeError("item form not opened")

        fill(t, "#bit-form-field-7", item)
        for label, value in fields:
            if not click_text(t, ("Adicionar campo", "Add field"), "button,a"):
                raise RuntimeError("'Adicionar campo' not found")
            time.sleep(1.5)
            fill(t, "#fieldLabel", label)
            time.sleep(1)
            click_text(t, ("Adicionar", "Add"))
            time.sleep(1.5)
            if fill_last_empty_field(t, value) == "missing":
                raise RuntimeError(f"field value input not found for {label}")
            time.sleep(1)
        if not click_text(t, ("Salvar", "Save")):
            raise RuntimeError("save button not found")
        time.sleep(6)

        if "itemId=" not in (t.js("location.href") or ""):
            raise RuntimeError(f"item not saved: {t.js('location.href')}")
        return {"item": item, "webvault": webvault}
    finally:
        b.close()


# ----------------------------------------------------------------------------- VW instance

class Instance:
    def __init__(self, version):
        self.version = version
        self.port = free_port()
        self.base = f"https://127.0.0.1:{self.port}"
        self.name = f"vwcompat-{version.replace('.', '')}-{self.port}"
        self.data = WORK / f"data-{self.port}"
        self.email = f"compat-{version.replace('.', '-')}@{LAB_EMAIL_DOMAIN}"
        self.org = f"CompatOrg {version}"
        self.item = f"compat-item-{version}"
        if not re.fullmatch(r"\d+\.\d+\.\d+", version):
            raise ValueError(f"unexpected version format: {version!r}")
        self.namespace = f"{TARGET_NAMESPACE_PREFIX}-{version.replace('.', '-')}-{self.port}"
        self.namespace_created = False
        self.kubeconfig = None
        self.fields = [("namespaces", self.namespace), ("secret-name", self.item), ("token", "abc123")]

    def start(self):
        cert, key = ensure_cert()
        self.data.mkdir(parents=True, exist_ok=True)
        sh([CONTAINER_RUNTIME, "rm", "-f", self.name])  # leftover from an interrupted run
        r = sh([CONTAINER_RUNTIME, "run", "-d", "--name", self.name,
                "-p", f"{self.port}:443",
                "-v", f"{self.data}:/data",
                "-v", f"{cert}:/data/cert.pem:ro", "-v", f"{key}:/data/key.pem:ro",
                "-e", 'ROCKET_TLS={certs="/data/cert.pem",key="/data/key.pem"}',
                "-e", "ROCKET_PORT=443",
                "-e", "SIGNUPS_ALLOWED=true",
                "-e", "LOG_LEVEL=warn",
                "-e", f"DOMAIN={self.base}",
                "-e", f"ADMIN_TOKEN=compat-{uuid.uuid4().hex}",
                f"docker.io/vaultwarden/server:{self.version}"])
        if r.returncode != 0:
            raise RuntimeError(f"podman run failed: {r.stderr.strip()[:300]}")
        for _ in range(90):
            try:
                urllib.request.urlopen(self.base + "/api/config", timeout=2,
                                       context=_noverify())
                return
            except Exception:
                time.sleep(1)
        raise RuntimeError("Vaultwarden did not answer /api/config in 90s")

    def stop(self):
        sh([CONTAINER_RUNTIME, "rm", "-f", self.name])
        shutil.rmtree(self.data, ignore_errors=True)

    def read_db(self):
        db = WORK / f"db-{self.port}.sqlite3"
        sh([CONTAINER_RUNTIME, "cp", f"{self.name}:/data/db.sqlite3", str(db)])
        sh([CONTAINER_RUNTIME, "cp", f"{self.name}:/data/db.sqlite3-wal", str(db) + "-wal"])
        return db

    def api_key(self):
        mk = hashlib.pbkdf2_hmac("sha256", MASTER_PW.encode(), self.email.lower().encode(), 600000, 32)
        mph = base64.b64encode(hashlib.pbkdf2_hmac("sha256", mk, MASTER_PW.encode(), 1, 32)).decode()
        tok = _post(f"{self.base}/identity/connect/token", dict(
            grant_type="password", username=self.email, password=mph, scope="api offline_access",
            client_id="web", deviceType="10", deviceIdentifier=str(uuid.uuid4()), deviceName="compat"))
        at = tok["access_token"]
        ak = _post(f"{self.base}/api/accounts/api-key", {"masterPasswordHash": mph},
                   {"Authorization": f"Bearer {at}"}, form=False)["apiKey"]
        prof = json.loads(_get(f"{self.base}/api/accounts/profile",
                               {"Authorization": f"Bearer {at}"}))
        return prof["id"], ak, prof["organizations"][0]["id"]


def _noverify():
    import ssl
    ctx = ssl.create_default_context()
    ctx.check_hostname = False
    ctx.verify_mode = ssl.CERT_NONE
    return ctx


def _req(url, data=None, headers=None, form=True):
    body = None
    if data is not None:
        body = urllib.parse.urlencode(data).encode() if form else json.dumps(data).encode()
    r = urllib.request.Request(url, data=body, method="POST" if body else "GET")
    r.add_header("Bitwarden-Client-Version", CLIENT_VERSION)
    r.add_header("User-Agent", f"Bitwarden_Desktop/{CLIENT_VERSION}")
    if body:
        r.add_header("Content-Type",
                     "application/x-www-form-urlencoded" if form else "application/json")
    for k, v in (headers or {}).items():
        r.add_header(k, v)
    with urllib.request.urlopen(r, timeout=30, context=_noverify()) as x:
        return x.read().decode()


def _post(url, data, headers=None, form=True):
    return json.loads(_req(url, data, headers, form))


def _get(url, headers=None):
    return _req(url, None, headers)


# ----------------------------------------------------------------------------- VKS run

def run_vks(inst, vks_image):
    uid, secret, org_id = inst.api_key()
    cert, _ = ensure_cert()

    # One kubeconfig per worker: parallel runs must not truncate each other's file.
    kubeconfig = WORK / f"kubeconfig-{inst.port}.yaml"
    src = Path(os.environ.get("KUBECONFIG") or (Path.home() / ".kube" / "config"))
    text = src.read_text()
    if KUBE_CONTEXT:
        text = re.sub(r"(?m)^current-context:.*$", f"current-context: {KUBE_CONTEXT}", text, count=1)
    kubeconfig.write_text(text)

    inst.kubeconfig = kubeconfig
    kubectl = [KUBECTL, "--kubeconfig", str(kubeconfig)]
    if KUBE_CONTEXT:
        kubectl += ["--context", KUBE_CONTEXT]
    # The item targets inst.namespace; without it the VKS skips the secret (no reconciliation).
    create_ns = subprocess.run([*kubectl, "create", "ns", inst.namespace], capture_output=True)
    inst.namespace_created = create_ns.returncode == 0
    for _ in range(20):
        phase = subprocess.run([*kubectl, "get", "ns", inst.namespace, "-o",
                                "jsonpath={.status.phase}"], capture_output=True, text=True)
        if phase.stdout.strip() == "Active":
            break
        time.sleep(1)

    tag = f"vkscompat-{inst.version.replace('.', '')}-{inst.port}"
    log = WORK / f"log-{inst.port}.txt"
    cmd = [CONTAINER_RUNTIME, "run", "--rm", "--name", tag, "--network=host",
           "-e", f"BW_CLIENTID=user.{uid}", "-e", f"BW_CLIENTSECRET={secret}",
           "-e", f"VAULTWARDEN__MASTERPASSWORD={MASTER_PW}",
           "-e", f"VAULTWARDEN__SERVERURL={inst.base}",
           "-e", f"VAULTWARDEN__ORGANIZATIONID={org_id}",
           "-e", f"VAULTWARDEN__ORGANIZATIONNAME={inst.org}",
           "-e", f"VAULTWARDEN__EMAIL={inst.email}",
           "-e", "KUBERNETES__INCLUSTER=false", "-e", f"KUBERNETES__DEFAULTNAMESPACE={inst.namespace}",
           "-e", "SYNC__DRYRUN=true", "-e", "SYNC__DELETEORPHANS=false",
           "-e", "SYNC__CONTINUOUSSYNC=false", "-e", "SYNC__SYNCINTERVALSECONDS=3600",
           "-e", "LOGGING__LOGLEVEL__DEFAULT=Information", "-e", "DATABASE_PATH=/tmp/sync.db",
           "-e", "SSL_CERT_FILE=/cert.pem",
           "-v", f"{cert}:/cert.pem:ro", "-v", f"{kubeconfig}:/kube/config:ro",
           "-e", "KUBECONFIG=/kube/config", vks_image]

    timed_out = False
    returncode = 0
    with open(log, "w") as f:
        try:
            proc = subprocess.run(cmd, stdout=f, stderr=subprocess.STDOUT, timeout=180)
            returncode = proc.returncode
        except subprocess.TimeoutExpired:
            timed_out = True
            returncode = -1
            f.write("\n[TIMEOUT]\n")

    if returncode == 125:
        # The container runtime refused to start the image: a launch problem, not a VKS verdict.
        first_error = next((ln for ln in log.read_text(errors="ignore").splitlines()
                            if "rror" in ln), "")[:200]
        raise RuntimeError(f"container runtime could not start the VKS image (exit 125): {first_error}")

    text = log.read_text(errors="ignore")
    # Item detection alone proves nothing: the secret is only reconciled after the namespace
    # check. Require the dry-run reconciliation line for this item.
    synced = bool(re.search(rf"\[DRY RUN\] Would (sync item {re.escape(inst.item)}|apply)", text))
    already_ok = bool(re.search(r"Up-to-date: [1-9]", text)) and f"Namespace '{inst.namespace}' does not exist" not in text
    reconciled = (synced or already_ok) and f"Namespace '{inst.namespace}' does not exist" not in text
    return {
        "pad_errors": text.count("DecryptString failed"),
        "secrets_detected": len(re.findall(r"Secret '[^']*' .*detected", text)),
        "item_name_decoded": bool(re.search(rf"Secret '{re.escape(inst.item)}'", text)),
        "reconciled": reconciled,
        "process_failed": timed_out or returncode != 0,
        "returncode": returncode,
        "timed_out": timed_out,
        "vks_log": str(log),
    }


# ----------------------------------------------------------------------------- per version

def webvault_version(inst):
    try:
        html = _get(inst.base + "/")
        m = re.findall(r"\b(20\d\d\.\d+\.\d+)\b", html)
        return m[0] if m else None
    except Exception:
        return None


def cleanup_namespace(inst):
    """Delete the lab namespace, but only when this run created it."""
    if not getattr(inst, "namespace_created", False) or inst.kubeconfig is None:
        return
    kubectl = [KUBECTL, "--kubeconfig", str(inst.kubeconfig)]
    if KUBE_CONTEXT:
        kubectl += ["--context", KUBE_CONTEXT]
    subprocess.run([*kubectl, "delete", "ns", inst.namespace, "--wait=false"], capture_output=True)


def test_version(version, vks_version, vks_image=None):
    vks_image = vks_image or vks_image_ref(vks_version)
    inst = Instance(version)
    started = time.time()
    try:
        inst.start()
        seeded = seed_via_webvault(inst.base, inst.email, inst.org, inst.item, inst.fields)
        wv = seeded.get("webvault")

        db = inst.read_db()
        conn = __import__("sqlite3").connect(db)
        has_key = False
        try:
            for (k,) in conn.execute("select key from ciphers"):
                if k:
                    has_key = True
                    break
        finally:
            conn.close()
        db.unlink(missing_ok=True)
        Path(str(db) + "-wal").unlink(missing_ok=True)

        vks = run_vks(inst, vks_image)
        ok = (vks["pad_errors"] == 0 and vks["item_name_decoded"] and vks["reconciled"]
              and not vks["process_failed"])
        return {
            "version": version,
            "vks_version": vks_version,
            "webvault": wv,
            "has_item_key": has_key,
            "vks_image": vks_image,
            "ok": ok,
            "pad_errors": vks["pad_errors"],
            "secrets_detected": vks["secrets_detected"],
            "item_name_decoded": vks["item_name_decoded"],
            "reconciled": vks["reconciled"],
            "vks_returncode": vks["returncode"],
            "duration_s": round(time.time() - started, 1),
            "tested_at": time.strftime("%Y-%m-%dT%H:%M:%S%z"),
        }
    finally:
        inst.stop()
        cleanup_namespace(inst)


# ----------------------------------------------------------------------------- report

def versions_of(state):
    return sorted({r["version"] for r in state["cells"].values()}, key=semver_key)


def map_targets(state, latest_vks):
    """Vaultwarden versions with a recorded failure on the newest VKS: the ones --map walks back."""
    return [vw for vw in versions_of(state)
            if (state["cells"].get(cell_key(vw, latest_vks)) or {}).get("ok") is False]


def recommended_vks(state, vw, columns):
    """Newest VKS release that passed for this Vaultwarden version (columns: newest first)."""
    for vks in columns:
        rec = state["cells"].get(cell_key(vw, vks))
        if rec and rec.get("ok"):
            return vks
    return None


def write_report(state, pending, gate=None):
    cells = state["cells"]
    # Only released tags make columns: test images (pr-28-bd7b7ac6) are cells, not versions.
    columns = sorted({r.get("vks_version") or image_version(r.get("vks_image", ""))
                      for r in cells.values()
                      if re.fullmatch(r"\d+\.\d+\.\d+",
                                      r.get("vks_version") or image_version(r.get("vks_image", "")))},
                     key=semver_key, reverse=True)
    rows = sorted({r["version"] for r in cells.values()}, key=semver_key, reverse=True)
    fails = [r for r in cells.values() if not r["ok"]]
    gate_rec = cells.get(cell_key(*gate)) if gate else None
    gate_state = ("OK" if gate_rec and gate_rec["ok"] else
                  "FALHA" if gate_rec else "não testado")

    html = ["""<!doctype html><html lang="pt-BR"><head><meta charset="utf-8">
<title>VKS × Vaultwarden — matriz de compatibilidade</title>
<style>
:root{color-scheme:light dark}
body{font:14px/1.5 system-ui,-apple-system,"Segoe UI",sans-serif;margin:0;padding:22px 26px;color:var(--foreground,#1a1a1a);background:transparent}
h1{font-size:18px;margin:0 0 4px}h2{font-size:14px;margin:22px 0 8px}
.sub{color:var(--muted-foreground,#666);margin-bottom:16px}
table{border-collapse:collapse;width:100%;font-size:13px}
th,td{border:1px solid var(--border,#ddd);padding:6px 9px;text-align:left}
th{background:var(--card,#f6f6f6);white-space:nowrap}
code{font-family:ui-monospace,Menlo,monospace;font-size:12px}
.bad{color:#b42318;font-weight:600}.good{color:#067647;font-weight:600}
.mut{color:var(--muted-foreground,#888)}
.note{border-left:3px solid var(--accent,#4a7dff);background:var(--card,#f7f8fa);padding:8px 12px;margin:12px 0}
</style></head><body>""",
            "<h1>VKS × Vaultwarden — matriz de compatibilidade</h1>",
            f'<div class="sub">last run: {time.strftime("%Y-%m-%d %H:%M")} · '
            f'<code>{len(cells)}</code> cells · '
            f'<code>{len(rows)}</code> Vaultwarden versions · '
            f'<code>{len(columns)}</code> VKS releases</div>']

    if gate:
        cls = "good" if gate_state == "OK" else "bad"
        html.append(f'<div class="note"><b>Gate:</b> Vaultwarden <code>{gate[0]}</code> × '
                    f'VKS <code>{gate[1]}</code> → <span class="{cls}">{gate_state}</span>. '
                    'The newest release of each must always pass; older Vaultwarden versions may '
                    'need an older VKS (see the last column).</div>')

    html.append("<h2>Matriz</h2><table><thead><tr><th>Vaultwarden</th>"
                + "".join(f"<th>VKS {c}</th>" for c in columns)
                + "<th>VKS recomendado</th></tr></thead><tbody>")
    for vw in rows:
        html.append(f"<tr><td><b>{vw}</b></td>")
        for vks in columns:
            rec = cells.get(cell_key(vw, vks))
            if not rec:
                html.append('<td class="mut">–</td>')
                continue
            cls = "good" if rec["ok"] else "bad"
            label = "OK" if rec["ok"] else "falha"
            tip = (f'{rec["tested_at"][:16]} · pad errors {rec["pad_errors"]} · '
                   f'secrets {rec["secrets_detected"]} · ciphers.key '
                   f'{"yes" if rec["has_item_key"] else "no"}')
            html.append(f'<td class="{cls}" title="{tip}">{label}</td>')
        best = recommended_vks(state, vw, columns)
        newest = columns[0] if columns else None
        if best is None:
            html.append('<td class="bad">nenhum testado</td>')
        elif best == newest:
            html.append(f'<td class="good">{best} (atual)</td>')
        else:
            html.append(f'<td>{best}</td>')
        html.append("</tr>")
    html.append("</tbody></table>")

    if fails:
        broken = sorted({r["version"] for r in fails if not r.get("ok")}, key=semver_key)
        html.append(f'<p class="sub">{len(fails)} célula(s) falharam em '
                    f'{len(broken)} versão(ões) do Vaultwarden: {", ".join(broken)}. '
                    'Itens criados por essas versões do web vault carregam '
                    '<code>ciphers.key</code> (chave por item).</p>')

    if pending:
        html.append("<h2>Pending</h2><ul>" + "".join(f"<li>{v}</li>" for v in pending) + "</ul>")
    html.append('<h2>How it works</h2><p class="sub">Each cell runs a throwaway Vaultwarden container '
                'with a self-signed TLS cert; a user+org+item is created <b>through the bundled web vault '
                'UI</b> (the client defines the key format), the sqlite is inspected (<code>ciphers.key</code>) '
                'and the VKS image runs in <code>SYNC__DRYRUN</code> against it. Failure = padding error or '
                'item name could not be decoded.</p>')
    html.append("</body></html>")

    rendered = "\n".join(html)
    REPORT.parent.mkdir(parents=True, exist_ok=True)
    REPORT.write_text(rendered)
    # Copy inside the workspace too so CI can upload it as an artifact.
    (WORK / "report.html").write_text(rendered)
    return rows, fails


# ----------------------------------------------------------------------------- main

def resolve_latest_vks(min_version):
    """The newest published VKS release; VKS_IMAGE pins an explicit tag instead."""
    if os.environ.get("VKS_IMAGE"):
        image = os.environ["VKS_IMAGE"]
        return image_version(image), image
    try:
        releases = vks_releases(min_version)
    except Exception as e:
        print(f"warning: could not list VKS releases ({e}); falling back to {DEFAULT_VKS_IMAGE}",
              file=sys.stderr)
        releases = []
    if releases:
        return releases[0], vks_image_ref(releases[0])
    return image_version(DEFAULT_VKS_IMAGE), DEFAULT_VKS_IMAGE


def main():
    ap = argparse.ArgumentParser(description="Vaultwarden × VKS compatibility matrix")
    ap.add_argument("--versions", nargs="*", help="Vaultwarden versions to test")
    ap.add_argument("--vks-versions", nargs="*",
                    help="VKS releases to test against them (default: the newest published one)")
    ap.add_argument("--max-new", type=int, default=3)
    ap.add_argument("--check", action="store_true")
    ap.add_argument("--min-version", default="1.37.0",
                    help="oldest Vaultwarden version to consider")
    ap.add_argument("--min-vks-version", default="2.0.0",
                    help="oldest VKS release the matrix walks back to")
    ap.add_argument("--max-vks-back", type=int, default=3,
                    help="how many older VKS releases --map tries per failing version")
    ap.add_argument("--recheck", action="store_true", help="re-test cells already in state")
    ap.add_argument("--jobs", type=int, default=int(os.environ.get("COMPAT_JOBS", "1")),
                    help="cells tested in parallel (each one gets its own port/container/profile)")
    ap.add_argument("--gate", action="store_true",
                    help="only newest Vaultwarden × newest VKS; exit non-zero when it breaks")
    ap.add_argument("--map", dest="map_vks", action="store_true",
                    help="for versions that fail the newest VKS, find the newest VKS that still works")
    args = ap.parse_args()

    WORK.mkdir(parents=True, exist_ok=True)
    state = load_state()
    latest_vks, latest_image = resolve_latest_vks(args.min_vks_version)

    def run_batch(pairs):
        """Test (vw, vks) pairs, recording every verdict as it lands. Returns (fails, errors)."""
        ensure_cert()
        print(f"== testing {len(pairs)} cell(s): "
              + ", ".join(f"{vw}×{vks}" for vw, vks in pairs), flush=True)

        def one(pair):
            vw, vks = pair
            image = latest_image if vks == latest_vks else vks_image_ref(vks)
            try:
                return pair, image, test_version(vw, vks, image), None
            except Exception as e:  # harness failure, not a product verdict
                return pair, image, None, str(e)[:300]

        if args.jobs > 1 and len(pairs) > 1:
            from concurrent.futures import ThreadPoolExecutor
            with ThreadPoolExecutor(max_workers=min(args.jobs, len(pairs))) as pool:
                results = list(pool.map(one, pairs))
        else:
            results = [one(pair) for pair in pairs]

        fails, errors = [], []
        for (vw, vks), image, res, err in results:
            key = cell_key(vw, vks)
            if err:
                # Harness failure, not a product verdict: the cell stays pending.
                state["errors"][key] = {
                    "version": vw, "vks_version": vks, "vks_image": image,
                    "error": err, "at": time.strftime("%Y-%m-%dT%H:%M:%S%z")}
                errors.append((vw, vks))
                print(f"   {vw} × {vks}: harness error: {err}", flush=True)
            else:
                assert res is not None  # `one()` returns a verdict or an error, never both
                state["cells"][key] = res
                state["errors"].pop(key, None)
                if not res["ok"]:
                    fails.append((vw, vks))
                print(f"   {vw} × {vks}: {'OK' if res['ok'] else 'FALHA'} webvault={res['webvault']} "
                      f"item_key={res['has_item_key']} pad={res['pad_errors']} "
                      f"secrets={res['secrets_detected']} ({res['duration_s']}s)", flush=True)
            save_state(state)
        return fails, errors

    # ---- gate: the newest Vaultwarden must work with the newest VKS. Nothing else is tested.
    if args.gate:
        try:
            vw = max(args.versions, key=semver_key) if args.versions else latest_vaultwarden(args.min_version)
        except Exception as e:
            print(f"cannot read Docker Hub tags: {e}", file=sys.stderr)
            sys.exit(2)
        if not vw:
            print(f"no Vaultwarden release >= {args.min_version} on Docker Hub", file=sys.stderr)
            sys.exit(2)
        pair = (vw, latest_vks)
        # Always run the gate cell: the cache is history, not proof about today's releases.
        run_batch([pair])
        write_report(state, [], gate=pair)
        rec = state["cells"].get(cell_key(*pair))
        ok = bool(rec and rec["ok"]) and cell_key(*pair) not in state["errors"]
        print(f"gate: Vaultwarden {vw} × VKS {latest_vks} ({latest_image}) → "
              f"{'OK' if ok else 'FALHA'} · report: {REPORT}")
        sys.exit(0 if ok else 1)

    # ---- map: for every version that breaks the newest VKS, find the newest one that works.
    if args.map_vks:
        try:
            releases = vks_releases(args.min_vks_version)
        except Exception as e:
            print(f"cannot list VKS releases: {e}", file=sys.stderr)
            sys.exit(2)
        older = [v for v in releases if semver_key(v) < semver_key(latest_vks)][:args.max_vks_back]
        targets = map_targets(state, latest_vks)
        print(f"== mapping {len(targets)} version(s) that break VKS {latest_vks} back through "
              f"{', '.join(older) or 'no older release'}", flush=True)
        for vw in targets:
            for vks in older:
                key = cell_key(vw, vks)
                if key not in state["cells"] or key in state["errors"]:
                    run_batch([(vw, vks)])
                if (state["cells"].get(key) or {}).get("ok"):
                    print(f"   support: Vaultwarden {vw} → VKS {vks}", flush=True)
                    break
            else:
                print(f"   support: Vaultwarden {vw} → no VKS release >= {args.min_vks_version} "
                      f"passes yet", flush=True)
        write_report(state, [])
        print(f"report: {REPORT}")
        sys.exit(0)

    # ---- incremental: new Vaultwarden releases against the newest VKS.
    if args.versions:
        candidates = args.versions
    else:
        try:
            candidates = [v for v in dockerhub_versions()
                          if semver_key(v) >= semver_key(args.min_version)]
        except Exception as e:
            print(f"warning: docker hub check failed ({e}); using state only", file=sys.stderr)
            candidates = []

    targets = sorted({v for v in (args.vks_versions or [latest_vks])},
                     key=semver_key, reverse=True)

    def is_pending(vw):
        return args.recheck or any(
            cell_key(vw, vks) in state["errors"] or cell_key(vw, vks) not in state["cells"]
            for vks in targets)

    pending = [v for v in sorted(candidates, key=semver_key) if is_pending(v)]
    if args.check:
        print(json.dumps({"pending": pending, "vks": targets, "cells": len(state["cells"])}))
        return

    if not pending:
        write_report(state, [])
        print(f"nothing new (Vaultwarden >= {args.min_version} × VKS {', '.join(targets)}); "
              f"{len(state['cells'])} cell(s) in history; report: {REPORT}")
        return

    # Explicit versions are a direct request: test all of them, ignore the incremental limit.
    batch = pending if args.versions else pending[:args.max_new]
    pairs = [(vw, vks) for vw in batch for vks in targets
             if args.recheck or cell_key(vw, vks) in state["errors"]
             or cell_key(vw, vks) not in state["cells"]]
    fails, errors = run_batch(pairs)
    rest = [v for v in pending if v not in batch]
    write_report(state, rest)
    print(f"\n{len(state['cells'])} cell(s) in history · report: {REPORT}")
    if errors:
        print(f"harness errors (kept pending): {', '.join(f'{v}×{k}' for v, k in errors)}")
    # Exit reflects this run: a failure, or cells the harness could not judge.
    sys.exit(1 if (fails or errors) else 0)


if __name__ == "__main__":
    main()
