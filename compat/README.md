# Vaultwarden × VKS compatibility harness

Answers two questions with one harness:

1. **Gate** — does the **newest VKS** work with the **newest Vaultwarden**? That must always be
   true, so it is the only blocking check.
2. **Matrix** — when a Vaultwarden version does break, which Vaultwarden versions does a given
   VKS release support? Each verdict is a cell keyed by `(<vaultwarden>, <vks>)`, so the report
   answers "I run Vaultwarden x.y.z, which VKS do I need?".

## Why it exists

What breaks the VKS is not the server, it is **the client that wrote the item**. Starting with
web vault **2026.10.x** (Vaultwarden **1.37.5**) every item carries its own key in
`ciphers.key`, and the item payload is encrypted with that key. A test that creates items
through the API with our own crypto cannot see that, so the harness drives the **web vault UI
bundled with each image**.

Measured: Vaultwarden **1.37.5** passes on VKS **2.2.1** and **2.2.0** and fails on **2.1.0**
(`DecryptString failed` ×7, no secret reconciled) — the per-item key unwrap landed in 2.2.0.

## What a run does

1. Resolves the Vaultwarden versions to test (Docker Hub) and the VKS release to test them
   against (newest ghcr tag, or `--vks-versions`).
2. For each cell, in parallel (`--jobs`):
   - starts `vaultwarden/server:<version>` in a throwaway container (self-signed TLS, sqlite in
     a temp dir, free port);
   - creates user + organization + item with custom fields **through the UI** in a headless
     Chromium (CDP, no Playwright);
   - reads the sqlite and checks whether the cipher got a `key`;
   - runs the VKS image against the instance (`SYNC__DRYRUN=true`) and counts
     `DecryptString failed`, decoded items and whether the secret name came out readable;
   - records the verdict, removes the container and the temp dir.
3. Regenerates `~/.television/artifacts/vks-compat/report.html` (the matrix).

Pass criteria: `pad_errors == 0`, at least one secret detected, the name decoded and the
dry-run reconciled.

## Usage

```bash
# gate only: newest Vaultwarden × newest VKS, exit 1 when it breaks (~2 min)
KUBE_CONTEXT=admin@ton-cluster python3 run_matrix.py --gate

# only check whether something is pending (cheap, ~1-2s)
python3 run_matrix.py --check

# test up to 3 new releases against the newest VKS, 2 in parallel
KUBE_CONTEXT=admin@ton-cluster python3 run_matrix.py --jobs 2 --max-new 3

# specific versions of both sides (fills matrix columns)
python3 run_matrix.py --versions 1.37.5 --vks-versions 2.2.0 2.1.0 --jobs 2

# for every version that breaks the newest VKS, walk back to the newest one that works
python3 run_matrix.py --map
```

| Variable | Default | Purpose |
|---|---|---|
| `VKS_IMAGE` | newest published release | pins the image under test (a PR tag, for instance) |
| `VKS_REPO` / `VKS_REGISTRY` | `antoniolago/vaultwarden-kubernetes-secrets` / `ghcr.io` | where releases are listed from |
| `KUBE_CONTEXT` | empty | rewrites the copied kubeconfig `current-context` for the dry-run (`admin@ton-cluster` locally; empty in CI where kind is the context) |
| `BROWSER_BIN` | helium → chrome → chromium | headless browser binary |
| `CONTAINER_RUNTIME` | podman if present, else docker | container runtime |
| `COMPAT_JOBS` | 1 | default parallelism |

Measured cost: ~2m20 for two cells in parallel (most of it is the UI seeding). With nothing
pending the run finishes in seconds.

## Scheduling

CI (recommended): `.github/workflows/vks-compat.yml` — Monday 06:00 UTC, `workflow_dispatch`
for specific versions, kind cluster for the dry-run, verdicts kept in the Actions cache and the
run artifact (the workflow only has `contents: read`: nothing is ever committed to the repo).

- The **gate** step is the only one that can turn the job red.
- The **matrix** step runs new releases and `--map`, and is `continue-on-error`: a Vaultwarden
  release that needs an older VKS shows up in the report, not as a red build.

Local alternative (systemd user timer). Replace `<checkout>` with the path where this
repository lives on your machine (`%h` expands to your home directory):

```ini
# ~/.config/systemd/user/vks-compat.service
[Service]
Type=oneshot
Environment=KUBE_CONTEXT=admin@ton-cluster
ExecStart=/usr/bin/python3 %h/<checkout>/compat/run_matrix.py --gate
```

```ini
# ~/.config/systemd/user/vks-compat.timer
[Timer]
OnCalendar=Mon 06:00
Persistent=true
[Install]
WantedBy=timers.target
```

## End-to-end scenario

`scenario_missing_namespace.py` recreates the "new secret only appears after a pod restart"
bug: it starts the VKS in continuous mode, inserts an item for a namespace that does not exist
yet, creates the namespace afterwards and asserts the Secret shows up within seconds, without
restarting anything. Run it with the same env vars as the matrix, plus `VKS_IMAGE` pointing at
the image you want to verify.

## Pitfalls already paid for

- **`runs-on` must be `ubuntu-24.04`.** On 26.04 `playwright install` dies with
  "Playwright does not support chromium on ubuntu26.04-x64". This harness does not use
  Playwright: it installs Chrome (`google-chrome-stable` .deb) and speaks CDP.
- **The web vault refuses to sign up over HTTP** ("Insecure URL not allowed"): always TLS, even
  self-signed. `Security.setIgnoreCertificateErrors` through CDP handles the warning.
- **Browse `127.0.0.1`, never `localhost`** — `localhost` may resolve to IPv6 and fails with
  `ERR_CONNECTION_RESET`.
- **The .NET runtime does not trust the lab cert**: mount it and set `SSL_CERT_FILE=/cert.pem`.
- **Without a cluster the sync does not run** (the VKS initialises the K8s client before
  fetching items): use kind in CI, a real cluster locally.
- **The UI changes between versions**: 1.37.5 uses "Adicionar → Credencial" with a field modal,
  1.37.2–1.37.4 use "Criar → Credencial" with the same modal. The script tries both and fails
  loudly, which is itself a signal that the client changed. 1.37.0 and 1.37.1 sign up on yet
  another page (`unexpected signup step: #/signup`), so the harness starts at 1.37.2
  (`--min-version`).
- **Container and namespace names must carry the cell**: two cells of the same Vaultwarden
  version (different VKS releases) run in parallel, so `vwcompat-<version>`, `vkscompat-<version>`
  and `compat-ns-<version>` collided — the second cell killed the first container and died with
  "signup form not found". Both names now end in the cell's port.
- **You cannot create an organization item through the API with a user token**: both
  `POST /api/ciphers` and `POST /api/ciphers/create` answer 422 on 1.37.5, so the scenario
  inserts the cipher straight into the sqlite with the org key.
