# yadbc

*Yet another database client.* A personal, fast, uncluttered PostgreSQL client:
a .NET 10 host (Kestrel on 127.0.0.1 + a Photino desktop window) with an Angular UI.

Windows and Linux. Passwords live in the OS's store: Windows Credential Manager, or the desktop keyring on Linux
(GNOME Keyring / KWallet through `secret-tool`). SSH tunnels use the system's OpenSSH (on Windows the built-in one,
so the Windows / 1Password SSH agent works).

Design and decisions: [docs/design.md](docs/design.md) · UI debate verdict: [docs/ui-debate-verdict.md](docs/ui-debate-verdict.md)

## Layout

```
src/Yadbc.Host/   .NET host — modules by domain: Connections/, Query/, Hosting/
web/              Angular (zoneless) + CDK + Tailwind; builds into src/Yadbc.Host/wwwroot
src/Yadbc.Broker/ shared-connections broker (optional, k8s) — deploy/README.md
src/Yadbc.Contracts/ broker wire format, shared with the host
tests/            broker tests: dotnet test yadbc.slnx
deploy/           Helm chart and setup guide for the broker
dev/              throwaway Postgres for development (docker compose), the Windows installer script
docs/             design docs
```

## Install

`yadbc-win-Setup.exe` from a release. It installs per user into `%LocalAppData%\yadbc` (no admin), adds Start
menu and desktop shortcuts and an entry in *Apps* to uninstall it. It updates itself from the releases: a new
version downloads in the background and the status bar offers *Restart to update* (or it installs when you quit). Your
connections and settings live in `%AppData%\yadbc`, apart from the app, so updating or uninstalling keeps them.
The installer isn't signed yet: SmartScreen asks once (*More info → Run anyway*).

**Linux:** `yadbc.AppImage` from a release: `chmod +x yadbc.AppImage` and run it. It updates itself the same way.
It needs the system's web view and keyring tools (Debian / Ubuntu names):

```bash
sudo apt install libwebkit2gtk-4.1-0 libnotify4 libsecret-tools
```

Settings go to `~/.config/yadbc`.

Tag `v1.2.3` to release: CI builds the Windows installer and the Linux AppImage and attaches both to a GitHub
release. To build them locally, run this (output in `dist/release`; the Linux one also runs in git-bash):

```bash
powershell -ExecutionPolicy Bypass -File dev/package-windows.ps1 -Version 0.1.0
```

```bash
bash dev/package-linux.sh 0.1.0
```

### Privacy

This program will not transfer any information to other networked systems unless specifically
requested by the user or the person installing or operating it. It connects only to what you configure:
your databases (directly or through SSH / Kubernetes tunnels), optionally a shared-connections broker, and
optionally an AI endpoint (set by you or shared by your team's broker admin), which receives your questions
and the schema of the database you ask about. Its MCP server listens on this machine only, for an AI client
you connect yourself, and reads only the databases you allow. It doesn't check for updates or send telemetry.

## Run from source

```bash
docker compose -f dev/compose.yaml up -d --build   # test DB on 127.0.0.1:55433, user/password/db: yadbc (with HypoPG + pg_stat_statements)
npm --prefix web ci && npm --prefix web run build
dotnet run --project src/Yadbc.Host
```

## Develop

Live-reloading UI inside the desktop window:

```bash
npm --prefix web start                         # ng serve on :4200, proxies /api and /ws to :5179
YADBC_DEV_URL=http://localhost:4200 dotnet run --project src/Yadbc.Host
```

Without a window (debug in any browser): `YADBC_HEADLESS=1 dotnet run --project src/Yadbc.Host`
prints a `http://127.0.0.1:5179/#token=…` URL.

| Variable | Effect |
|---|---|
| `YADBC_HEADLESS=1` | No window; serve on a fixed port and print the URL |
| `YADBC_DEV_URL` | Window loads this URL (ng serve) instead of the built UI |
| `YADBC_PORT` | Fixed backend port (default: random, or 5179 in headless/dev mode) |
| `YADBC_DATA_DIR` | Where `connections.json` lives (default `%APPDATA%\yadbc`) |
| `YADBC_CREDENTIAL_PREFIX` | Credential Manager prefix instead of `yadbc` — give a test instance its own, so it never touches the real app's passwords and tokens |
| `YADBC_SSH` / `YADBC_KUBECTL` | Executables for tunnels (default: Windows OpenSSH, `kubectl` on PATH) |
| `YADBC_SSH_OPTIONS` | Extra options appended to every `ssh` tunnel command |

Passwords are stored in Windows Credential Manager under `yadbc:<connection id>`, never in files.

### Tunnels

**Edit connection → Connect** chooses Direct, **SSH tunnel** or **Kubernetes**. yadbc runs your own `ssh` or `kubectl`, so your SSH agent (Windows OpenSSH agent, 1Password…), `~/.ssh/config` aliases, kubeconfig and RBAC apply, and keeps the tunnel up while you use the connection.

- SSH: the host and port are the database *as the SSH server sees it* (`db.internal:5432`). The server's host key must already be trusted; connect once with `ssh <server>` in a terminal.
- Kubernetes: pick a kubeconfig, context and namespace (suggested from `~/.kube`), then a target such as `svc/postgres`, plus the port on that target.

Tests: `npm --prefix web test`

### Index advisor

Explain a query (Ctrl+E) and missing indexes show up next to the plan; the activity tab's **Index advisor** does the same for everything the database has been running. Two optional extensions on the server make it better:

- **pg_stat_statements** (workload view): `shared_preload_libraries = 'pg_stat_statements'`, restart, then `CREATE EXTENSION pg_stat_statements;` in the database.
- **HypoPG** (proof): install the `postgresql-<version>-hypopg` package, then `CREATE EXTENSION hypopg;`. yadbc then creates each suggested index *hypothetically* (nothing is built), re-plans, and shows the real cost difference. Without it the suggestions are heuristics, marked unverified.

### Dump

Right-click a schema → **Dump schema…**, or a connection → **Dump database…**: an SQL script or a `pg_restore` archive, structure and/or data. It runs your own `pg_dump` (yadbc doesn't ship one): it finds one on PATH, in the PostgreSQL install folder, or pgAdmin's, and needs one at least as new as the server. No pg_dump? Install the PostgreSQL client tools, or pgAdmin.

### AI assistant

Ctrl+I opens it in the drawer. Point it at any OpenAI-compatible endpoint (OpenAI, a LiteLLM proxy, vLLM, Ollama…: an endpoint URL, a key if it needs one, a model). It sees the statement under your cursor, its error and plan, and the schema of the tables involved — never result rows. Suggested SQL is only ever inserted, never run.

## Use with Claude (MCP)

yadbc can expose your connections to Claude Code as an MCP server — read-only, and only while yadbc runs.

1. In yadbc: **Ctrl+K → "MCP server for Claude…"**, switch it on, copy the command.
2. Run it once in a terminal:

   ```bash
   claude mcp add --transport http yadbc http://127.0.0.1:47800/mcp --header "Authorization: Bearer <token from the dialog>"
   ```

3. Per connection, **Edit connection → Allow Claude (MCP)** decides access (on for local/dev by default, off for prod).

Tools: `list_connections`, `describe_schema`, `run_query`, `explain_query`, `suggest_indexes`, `get_activity`. Every query runs in a rolled-back read-only transaction and shows up in yadbc's History as "Claude".

For anything it can't run itself (an UPDATE, a migration), Claude uses `open_in_tab`: the SQL lands in a new yadbc tab, **not run**, for you to read and run. Prod tabs open read-only as always.

## License

MIT — see [LICENSE](LICENSE).
