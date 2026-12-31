# Personal Server Manager

A Windows-hosted, owner-operated dashboard for Stash, Hydrus, Notes,
RandomPlotGenerator, Creative Writing Snippets, and local or external Calibre
libraries, plus Hydrus comics via Comic Companion. Search media, metadata, notes, ebooks, and comics
together, observe each endpoint independently, and start or stop managed servers.
GPU policy and general MCP management are not implemented. See
[REQUIREMENTS.md](REQUIREMENTS.md) for the broader target.

## Run Locally

Install the .NET 10 SDK, then run:

```powershell
dotnet run --project src/PersonalServerManager --launch-profile http
```

The launch profile binds to `localhost:5289`. Open the local page and create the
owner password during one-time enrollment. Use a unique password of at least 14
characters. Enrollment is accepted only from a loopback connection; no password
is shipped or stored in the repository. Sign in uses an HTTP-only, same-site
cookie, antiforgery protection, and a per-IP request limit.

The main page is a focused library search, with larger quick-access tiles for configured
backend web interfaces below the search bar until a search is submitted. Tiles default
to each application's own icon or logo; per-instance overrides (per library folder for
Calibre) in **Landing page tiles** accept a Material icon name, emoji, image URL/path,
or an image upload. Use the
gear icon to open **Server Management** (`/backends`), where Stash, Hydrus, SwarmUI, Calibre, Notes, Comic
Companion, RandomPlotGenerator, Creative Writing Snippets, and LLM / AI
instances are grouped by backend. Select an instance to see its details
and settings; managed lifecycle controls are available on its row. Stash,
Hydrus, SwarmUI, Calibre, Comic Companion, RandomPlotGenerator, and Creative
Writing Snippets support **External** and **Managed** modes; Notes are local
folders with optional Git sync, not managed servers. Use the search link to return
to the main page.

## LLM / AI

The **LLM / AI** group connects multiple OpenAI-compatible inference endpoints,
including llama.cpp and Strata. Public model aliases select an instance and its
upstream model ID. Several aliases can use the same instance; names are unique
and case-sensitive. They are separate from backend process names.

For **External**, enter the inference base URL, including `/v1` and any reverse
proxy prefix, plus an optional upstream API key. Keys are encrypted with Windows
DPAPI-backed Data Protection. Leaving the key blank on edit preserves it; use
the explicit clear option to remove it.

For **Managed llama.cpp**, select an existing native `llama-server.exe` and GGUF,
then configure its port, model identifier, context, cache precision, GPU layers,
parallel slots, and optional vision projector. For **Managed Strata**, select
the installation's native Python executable, Terminal `strata.py` script, and
an existing compatible run-config/profile file. Select its components directory
when the config references an installed engine component. PSM uses foreground serving,
not the detached `strata launch --no-tui` command. Install engines, dependencies,
and compatible model files separately; PSM does not download them on startup.
An arbitrary llama.cpp GGUF is not necessarily supported by Strata.

New managed instances bind to loopback. PSM does not adopt existing processes,
take occupied ports, or automatically start a backend for an inference request.
Use Start/Stop in management or opt into **Start with Personal Server Manager**.
Process state and inference readiness are shown separately. Stop a managed
instance before editing or removing it; removing it keeps model and install files.

Managed GPU instances default to the exclusive `gpu-0` resource group. Another
PSM-owned LLM in that group blocks a launch, including concurrent or startup
launches. Use different groups only for genuinely independent GPUs; leave the
group blank only for CPU-only workloads. This is not GPU discovery or a memory
fit check. LM Studio, SwarmUI, externally started models, and other unmanaged
workloads are outside this guard: check them yourself before starting a model.
PSM never automatically stops another workload to free GPU memory.

### Common inference endpoint

Open **Client connection and API key** in the LLM group to generate an inference
key. Copy it when generated; only its digest is stored. Rotation/revocation
invalidates the previous key. This key is separate from upstream credentials and
cannot access management. Browser sign-in alone does not authorize these routes.

- OpenAI-compatible base URL: `http://localhost:5289/api/llm/v1`
- `GET /models`: configured public aliases (not a readiness guarantee).
- `POST /chat/completions`: streaming and non-streaming requests.

Configure clients with that base URL, an alias such as `local-chat`, and your
inference key. For example, with the key already in a local environment variable:

```powershell
$headers = @{ Authorization = "Bearer $env:PSM_INFERENCE_KEY" }
$body = @{
    model = 'local-chat'
    messages = @(@{ role = 'user'; content = 'Reply with a short greeting.' })
    stream = $false
} | ConvertTo-Json -Depth 8
Invoke-RestMethod 'http://localhost:5289/api/llm/v1/chat/completions' `
    -Method Post -Headers $headers -ContentType 'application/json' -Body $body
```

Tool calls, reasoning, image content, and provider-specific options are forwarded
without inventing unsupported model capabilities. Unknown aliases and unavailable
targets return errors, not fallback to another model. A stopped managed instance
returns `503` with code `instance_stopped` without contacting its port; requests
never start it. Client-correctable upstream rejections (for example `400` context
overflow or `429`) keep their status and include the upstream error message;
other upstream failures map to `502`/`504`. Client disconnects cancel
upstream work; failed generations are not automatically retried. Redirects are
not followed. There is no general upstream/admin-path proxy, Responses interface,
embeddings endpoint, or new chat UI. Existing HTTPS/network restrictions still
apply; keep bearer keys off untrusted plaintext connections.

### Existing cover LLM settings

Before LLM autostart, PSM automatically imports saved cover endpoint/model and
managed prompt-server settings into `llm-instances.json`, including a
`cover-default` alias and Covers selection. Migration is atomic and repeatable
without duplicate imports. The original `cover-prompt-settings.json` and
`managed-prompt-server.json` files remain untouched for backup; after migration,
edit instance/lifecycle settings through LLM / AI, not those old files.
Back up the full manager data directory and key ring before moving installations.

Custom native executable arguments are retained as a compatibility launch mode,
without guessing equivalent provider flags. Review their network binding and GPU
behavior yourself. Imported blank model settings retain first-model discovery;
new aliases require an explicit upstream model ID. Invalid legacy files report
an error instead of being overwritten or silently reset. A clean installation
does not create an example server.

Covers now selects a configured instance/model alias and sends requests through
the same in-process routing used by the proxy. Its instructions, presets, text
excerpts, and image attachments are preserved. Removing the selected alias does
not silently select another model; choose a replacement in Covers.

## Stash

Add each external Stash instance using one base URL (for example,
`http://127.0.0.1:9999/`) and optional API key. The GraphQL endpoint is derived
by appending `/graphql`; there are no separate GraphQL and web URL inputs.
Managed Stash requires an absolute installation folder containing `stash-win.exe`
and a port; the manager connects to it over loopback and proxies browser links
through the signed-in manager. On launch, the manager updates the root `port`
value in that folder's `config.yml`, preserving other YAML values but not comments
or formatting. Invalid YAML is left untouched and prevents launch.
One query searches all categories
together. Results are combined across backends into Image, Video, Performer,
Studio, Tag, Marker, Collection, Note, Text/Ebook, and Comic grids. Stash searches
scenes, images, performers, studios, tags, scene markers, galleries, and groups;
galleries and groups share the Collection type. Empty types and sources are hidden.
Results are interleaved round-robin across backend instances, preserving each
source's ranking so one full source cannot crowd out the others. Each type
initially shows up to five results. Expand it to fetch up to 25 per
source and display up to 25 combined results, with an option to show everything
in each contributing source. Stash results open in Stash. Supported Hydrus files
open in the browser through the signed-in app; other formats open their preview.
Thumbnails preserve their aspect ratio, with a larger preview on hover or keyboard
focus. Backend failures are reported separately without hiding healthy results.
Scene markers use their own screenshot through the authenticated preview proxy.
Search and expansion show explicit loading indicators while data is being fetched.
Status refreshes every 15 seconds on the Server Management page.
Search and observation do not mutate Stash library contents.

For a selected Stash instance, **Job options** saves scan and generate settings
per instance. **Start scan** and **Start generate** use those saved settings for
both external and managed instances. Job IDs and last observed status are shared
across browser tabs and refreshes in manager memory until the manager restarts;
Stash remains the source of job state. Stash must allow GraphQL
schema introspection so unsupported options can be detected before starting a job.

## Managed Lifecycle

Managed Stash, Hydrus, Comic Companion, RandomPlotGenerator, Creative Writing
Snippets, and each Calibre library have start/stop controls and an
opt-in **Start with Personal Server Manager** setting, applied at app launch.
Starting or restarting a managed instance first stops any process running from that same
installation — even one launched outside PSM — verifies it exited and its port is free, and
then launches a fresh PSM-owned process, so a stale or orphaned copy never blocks a start.
Stopping an instance likewise reclaims a process launched outside PSM when one runs from its
installation folder, so Stop never leaves an orphan behind. The manager does not adopt
processes from other installations or take over ports held by unrelated processes.
On normal app shutdown, Stash and Hydrus receive a
graceful GUI-close request, with up to 10 seconds to exit before a process-tree
kill and a further bounded 5-second wait. Calibre's headless server is killed
directly with a bounded 5-second exit wait. API health is separate from process
state. External servers remain under their owner's lifecycle control.

Managed SwarmUI listens on loopback by default. Enable **Listen on the local
network** while the instance is stopped to bind all IPv4 interfaces; connect
directly using the server's network address and configured port. This does not
route SwarmUI through the manager or its authentication. Configure SwarmUI
security and firewall rules for the networks allowed to connect.

## RandomPlotGenerator

In **Server Management**, add a RandomPlotGenerator instance. For **Managed**,
select an absolute published folder containing `RandomPlotGenerator.exe` from a
build that supports `PSM_PATH_BASE` and `RANDOMPLOT_DATA_DIRECTORY`, and choose a
port. The manager starts it on loopback; each managed instance needs a distinct
port. Instances can use the same published folder: each process has its own
`/managed/randomplot/<instance-id>` path base and, by default, a separate data
file under the manager's data directory. Removing an instance keeps its data.

Optionally select an absolute path to an existing data file. It is used and
modified directly, not imported; back it up first and do not share it between
running processes. Stop a managed instance before editing its configuration.
Start/stop and optional startup with the manager are available on its row and
details.

For **External**, enter the service's HTTP(S) base URL, including any path prefix;
the manager requests `api/groups` relative to that URL. The endpoint must be
reachable by the manager and return the RandomPlotGenerator group JSON. The
browser also needs to reach the external URL. The manager does not configure
credentials for the external service.

Search matches stored group names and values, including templates, not generated
outputs. Results appear under **Random Plot Generator** and open the matching
group in the generator. Managed browser links pass through the manager's
authenticated proxy; external links open the configured service directly.

Select an instance to see its MCP URL and a VS Code HTTP MCP configuration to
copy into `.vscode/mcp.json`. For managed instances this URL points directly to
the generator's loopback port and path base, not the manager proxy, so it works
only for a VS Code MCP client running on the server host. RandomPlotGenerator's
direct UI, API, and MCP endpoint have no built-in authentication; loopback is
not protection from other local processes or users. Keep its port private and
do not expose it to untrusted networks. The manager's login protects only access
through its proxy; it does not secure direct backend connections.

## Creative Writing Snippets

Open **Server Management** and add a Creative Writing Snippets instance. For
**Managed**, select an absolute installation folder containing
`CreativeWritingSnippets_MudBlazor.exe`; PSM starts and stops that process and
offers **Start with Personal Server Manager**. The app binds its own fixed
ports from its own `Program.cs` — `5163` for the Blazor web UI and `5288` for
the MCP HTTP endpoint — and PSM does not reconfigure them. For **External**,
enter the running app's web UI and MCP URLs instead.

Select an instance to see its MCP URL and a copyable HTTP MCP client
configuration (for example `{"mcpServers":{"cws":{"url":"http://127.0.0.1:5288/"}}}`)
for HTTP MCP clients such as VS Code or Hermes profiles. The MCP endpoint is
served at the root path of port 5288 by the referenced ModelContextProtocol
SDK version. A snippet database is shared between the web app and a separate
stdio MCP executable spawned per client session; PSM manages only the web app
process.

PSM does not search snippet contents yet; observation and search integration
is future work. The landing page links each instance's web UI. Like the other
direct backend endpoints, the app and its MCP endpoint have no built-in
authentication; keep the ports on a trusted network.

## Tools

Tools are helper apps that work on a backend's content rather than being a library
themselves. They have their own area below the backends on the landing page and in
**Server Management**, and are not searched.

### FastStash

FastStash captions and tags Stash media with OCR. For **Managed**, select a published
folder containing `FastStash_MudBlazor.exe` from a FastStash_Sharp build that supports
`PSM_PATH_BASE`, and choose a port (`5765` by default). PSM starts it on loopback and
serves it through its signed-in proxy. Its settings stay in the installation folder,
so each managed instance needs its own folder.

PSM can configure these connections for a managed instance. They are applied when
FastStash starts, shown as read-only in its settings, and never written to its files:

- **Stash instance:** used instead of the saved Stash URL. Media and links from a
  managed Stash also go through the proxy. FastStash does not send a Stash API key.
- **OCR Editor:** where **Open OCR Editor** leads. **Automatic** uses the first OCR
  Editor configured in PSM, preferring a managed one.
- **LLM model:** a public model alias from **LLM / AI**. FastStash calls the common
  inference endpoint with a private key that changes on every PSM start. Vision,
  temperature, token limit, and prompts remain FastStash settings.

Anything not connected uses the setting saved in FastStash. For **External**, enter the
running app's URL; PSM cannot configure its connections.

### OCR Editor

The OCR Editor edits OCR text and boxes on images, videos, and comic archives. For
**Managed**, select a published folder containing `OCR_Editor_Standalone.exe` from a
build that supports `PSM_PATH_BASE`, and choose a port (`5045` by default). It opens
files by path on the server, so keep an external instance on a trusted network.

## Comic Companion

Use a HydrusComicCompanion build that supports `PSM_COMIC_PATH_BASE`, then open
**Server Management** and select **Add Comic Companion instance**. Give each
instance a name and an API base URL. For external instances, the optional browser
URL controls where results open and must be reachable from the browser.
Each instance shows its catalog API status separately from its managed process state.

To let the manager launch your existing installation, select **Managed**,
select the source checkout or updated published folder, and use an HTTP URL with a
specific local IP and port. Loopback is recommended: the manager proxies the
interface and search links through its own authenticated URL and port. Stop any
independently running copy before starting the managed process, and restart managed
instances after upgrading so they receive the path-base configuration.

**Automatic sync** is off by default. When enabled for a managed process, it syncs
at startup and again 60 minutes after each completed run by default. You can also
sync manually in Companion. Run a regular sync once after upgrading to populate
page tags for previously synced comics and imagesets. Search uses the cached
catalog, including OCR from the configured Hydrus note or manual OCR sync.
Comics appear alongside Calibre comics, and imagesets appear under **Collection**.
Results open the first readable page or image directly. Keep the Companion service
on a trusted LAN; its catalog endpoint does not require a login.

## Hydrus

Enable the Client API in Hydrus under `services -> edit`, and create an access
key under `services -> review`. Add an instance using its Client API base URL
(normally `http://127.0.0.1:45869/`) and key. The key needs **Search for and fetch
files** permission for previews, and **Manage pages** only for the explicit
desktop-open action. Keys are encrypted with the same Windows DPAPI-backed
mechanism as Stash keys, in a separate configuration file and protection scope.

Managed Hydrus additionally requires an absolute installation folder containing
`hydrus_client.exe`. Its Client API URL and access key are still required: configure
them in Hydrus yourself. Launching the executable does not enable or configure
the Client API.

Hydrus searches use comma-separated tags/predicates, preserving spaces within
each tag. For example, `blue sky, landscape` searches for both tags. Stash uses
the whole query as free text. Preview search is read-only and fetches at most
five files initially, or 25 on expansion, and their basic metadata. Hydrus files are labeled by file ID and
MIME type; the Client API is not a browser-based library UI.

**Open query in Hydrus** explicitly creates and focuses a search page in the
Hydrus desktop client, without the preview limit. This changes the desktop
session, not the library contents, and never happens automatically during
search or observation. The app serializes Hydrus search/metadata pairs because
tag-restricted keys may retrieve only their most recently searched IDs;
external clients reusing the same key can still interfere, so issue this app
its own key. Connection errors and missing permissions are surfaced rather
than silently falling back to another action.

See the [official Client API documentation](https://hydrusnetwork.github.io/hydrus/developer_api.html)
and [adapter contract notes](src/PersonalServerManager/Hydrus/README.md).

Hydrus tag autocomplete is searched independently using the read-only
`GET /add_tags/search_tags` endpoint. Tag results start a search for the selected
tag; no tag is created or edited. Endpoint permissions and failures are isolated
from file search. The configured access key must permit tag search as well as
the file operations you use.

## Notes And Calibre

On **Server Management**, add folders under **Notes** or **Calibre**. Notes and
managed Calibre require an absolute Windows drive path visible to the app's
account. Multiple libraries are supported; paths are configuration, not hardcoded
defaults. Example sources:

- Notes: `C:\ProgrammingProjects\StoryWriting`
- Calibre: `M:\CALIBRE\Calibre Text`
- Calibre: `M:\CALIBRE\SFW Comics`

Notes search `.md`, `.markdown`, and `.txt` filenames and UTF-8 text recursively,
using a literal case-insensitive query. Files larger than 1 MiB, non-UTF-8 files,
binary content, and symbolic links/junctions are skipped. A search scans at most
10,000 directory entries and 32 MiB of note content; matches beyond these bounds
are not returned. Notes open in a browser reader with Markdown formatting. Raw
HTML and remote resources are disabled, and the original note remains available.

Notes offer a manual Git pull and opt-in **Auto Git pull** at app startup and
every 15 minutes. Git must be installed and the configured folder must itself be
the repository root, not a subfolder. Pulls require a clean working tree including
staged, unstaged, and untracked files, and use fast-forward-only updates without
rebase or autostash. Each attempt is limited to two minutes. Configure upstream
and credentials outside the app using a safe credential helper or SSH setup;
sync is noninteractive, disables hooks and prompts, and requires known SSH hosts.
Dirty trees, divergent history, unavailable credentials, and timeouts are reported
without discarding local changes.

Managed Calibre libraries must contain `metadata.db`. Search covers titles,
authors, tags, and comments, not full book contents. Supported formats determine
the result category, not separate ebook/comic backend kinds: EPUB/PDF and other
text formats appear in Text/Ebook, while CBZ/CBR and other comic archives appear
in Comic. A book with supported formats in both categories appears in both.
No conversion is performed. Covers are shown
when available. With a Content Server connection, results open Calibre's browser
reader (or the browser's PDF viewer) and offer a separate file download. SQLite is
opened read-only. Book descriptions from Calibre comments are shown as bounded,
plain-text excerpts with an expandable full description when available. SQLite uses
immutable reads; uncheckpointed WAL changes are not visible.
Keep the library stable while searching; use a read-only snapshot if another
process is actively editing it. Search and reading never change metadata or book files.

Each Calibre library folder has a landing tile linking directly to its book list
(`#library_id=...&panel=book_list`). Configure per-library
icons and uploads in **Landing page tiles**. Icons follow folder order when paths are edited.

Expanded local groups link to an authenticated, paginated source view. File and
cover routes also require sign-in, reject path traversal/reparse points, and
expose opaque item IDs rather than physical paths. Local configuration is stored
alongside the other backend settings in `local-libraries.json`.

To enable reading on the manager PC, select **Managed** in each Calibre library,
set its own loopback port (default `8080`; use distinct ports for concurrent
libraries), and optionally select an installation folder. The default is
`%ProgramFiles%\Calibre2`; the folder must contain `calibre-server.exe`. Each
library has its own server process and discovered reader library ID. Without a
running managed reader, local search and downloads remain available.

**External** Calibre uses a Content Server URL and library ID without a local
folder. The HTTP adapter reads metadata, covers, and files, with at most 10,000
search candidates, 8 MiB per metadata response, and 5 MiB per cover. It does not
store or send Calibre login credentials: servers requiring login cannot be
API-searched unless an owner-managed reverse proxy grants read-only access to
Personal Server Manager. Browser reader links may still prompt for login.
Managed Calibre is loopback-only with no authentication; do not expose its port.
Its browser interface, reader links, and file downloads are proxied through
Personal Server Manager and require sign-in, including when accessed from a LAN
device. See [Calibre hosting](docs/calibre-hosting.md) for external hosting and
TLS guidance.

## Cover Studio

Open **Cover studio** from the top navigation to search a Calibre library, generate
an editable image prompt with an OpenAI-compatible chat-completions server, and
generate a cover with a configured SwarmUI instance. The prompt service defaults
to `http://127.0.0.1:8080/v1`; its endpoint, optional model, and prompt-writing
instruction are configurable and saved in Cover studio's prompt service settings.
Leave the model empty to use the first model returned by `/v1/models`.
Image size is the longest side; the other dimension is rounded to a multiple of
64 pixels, so the resulting dimensions may slightly differ from the selected ratio.
The prompt service does not currently send API keys. If a managed Calibre server
uses port 8080, choose a different port for the language-model server.

An optional managed prompt server can be configured in Cover studio with an
executable, its arguments, and working directory. Configure the server itself to
listen on the prompt endpoint; starting the process does not guarantee its API
is ready. Only processes started by the manager are stopped by it. Arguments are
stored locally as plain text, so do not put credentials in them.

Review the generated image before selecting **Apply to Calibre**. Applying is
available for local managed libraries only, requires `calibredb.exe` and
`calibre-debug.exe` in the configured Calibre installation, and uses Calibre's
metadata tools. Stop all Calibre applications and servers, including on other
machines sharing the library, before applying a cover. External libraries remain
read-only. Search and generation do not change a book's cover.

## Network Access

For local development, use the `http` launch profile, which binds only to
loopback. To serve HTTP directly on a trusted private LAN, start the opt-in
`lan-http` profile:

```powershell
dotnet run --project src/PersonalServerManager --launch-profile lan-http
```

On the manager PC, open `http://localhost:5289` once to complete owner-password
enrollment; enrollment is intentionally limited to loopback. Find the PC's
private IPv4 address with `ipconfig`, then open `http://<PC-IPv4>:5289` from a
LAN device. If Windows Firewall blocks access, add an inbound rule in an
Administrator PowerShell window, restricted to the private profile and local
subnet:

```powershell
New-NetFirewallRule -DisplayName "Personal Server Manager (LAN)" -Direction Inbound -Action Allow -Protocol TCP -LocalPort 5289 -Profile Private -RemoteAddress LocalSubnet
```

HTTP sends passwords, session cookies, and app traffic without transport
encryption. Use this only on a trusted private network, keep the firewall
restricted to the local subnet, and do not port-forward the app to the internet.
The normal `http` profile remains loopback-only. For access beyond a trusted
LAN, use TLS at an owner-managed reverse proxy and configure its exact IP in
`ForwardedHeaders:KnownProxies`; forwarded headers from other addresses are not
trusted. For example:

```powershell
$env:ForwardedHeaders__KnownProxies__0 = "10.0.0.10"
```

Bind the app only to an address reachable by that proxy, and firewall the app
port so clients cannot bypass the proxy.

## Local Data And Recovery

By default, configuration and Data Protection keys are stored under
`%LOCALAPPDATA%\PersonalServerManager`. Stash/Hydrus API keys and the owner password
hash are protected with Windows DPAPI for the current Windows account. The
instance JSON contains connection metadata and protected key material, not
plaintext API keys.

Existing JSON instance/library IDs and protected API keys are preserved. Legacy
Calibre ebook/comic entries and their configured reader links remain supported.
The old global Calibre autostart setting is not automatically migrated and
currently remains disabled to avoid unexpected launches; enable startup explicitly
on each managed library.

To back up or restore the app, stop it and copy the complete
`PersonalServerManager` directory, including its `keys` subdirectory. Restore
it under the same Windows account on the same host before starting the app.
DPAPI-protected data is not portable to another Windows account or machine. If
the key ring is lost, protected API keys cannot be recovered; re-enter them in
the dashboard. If persisted JSON is invalid, the app reports the error and
leaves the file untouched rather than replacing it with defaults.

`PSM_DATA_DIRECTORY` can select an alternate data directory for isolated tests
or an explicitly managed deployment. Protect that directory and its backups as
owner data.

## Deployment

Run `.\Publish.ps1` from the repository root to test and publish a
framework-dependent Release build to `M:\Tools\PersonalServerManager`. The
script stops the deployed application, replaces all files in that folder,
verifies the copy, and restarts it with `M:\Tools\Start_PSM.bat`. Persistent
data in `%LOCALAPPDATA%\PersonalServerManager` is not replaced. Pass
`-SkipTests` to deploy without re-running tests.

The restarted application has no visible window. Run `.\Stop.ps1` to shut it
down together with the servers it manages.

## Development

```powershell
dotnet build src/PersonalServerManager/PersonalServerManager.csproj
dotnet test tests/PersonalServerManager.Tests/PersonalServerManager.Tests.csproj
```

Verified against Stash `v0.31.1`: observation, all three search categories, and
full-query links. Playwright checks cover combined results, five-result limits,
failure isolation, and desktop/mobile layout. Hydrus API version `96` was
reachable, but authenticated real-server search remains unverified until a key
is configured. Its header, search/metadata, encryption, cancellation, and
explicit desktop-page workflows are covered by deterministic tests and a
loopback browser fixture. No real credentials belong in source, examples, or
test data.