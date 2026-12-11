# home-llm-engine

Run a local LLM on one Windows PC and call it from your own apps and devices.

- **Download pipeline**: pinned llama.cpp build and model files, resumable, SHA256 verified.
- **Engine**: one model, one slot, requests queued. Restarts itself after a crash and retries a
  failed load.
- **Two endpoints**: OpenAI-compatible chat for agents (tools, streaming) and a simple one-shot call.
- **Disk KV cache**: each session's prompt state is saved to disk under a size cap and survives
  engine restarts.
- **Cloudflare Tunnel**: optional, and only ever points at the authenticated gateway.
- **Tray app**: a WebView2 panel with tabs for Model (manage profiles, chat), Dashboard (combined usage for today/week/month,
  live tokens in and out, recent requests), Resources (RAM, VRAM, GPU, KV cache sessions, today's usage), Connection (Tailscale,
  API key) and Settings. Usage combines all models. Cloud equivalent costs and cache savings display in HKD using the fixed
  reference conversion 1 USD = 7.80 HKD, with extra precision for small amounts. Calendar periods use the PC's local time;
  weeks start Monday. API prices, usage responses and stored costs remain in USD.

## Requirements

Windows x64, an NVIDIA GPU (CUDA 13.5 runtime), .NET 10 SDK, Microsoft Edge WebView2 Runtime (included in Windows 11). The profiles were tuned on an
RTX 5070 Ti 16 GB with 32 GiB RAM.

## Layout

```
config/
  app.json                 ports, KV cache size, tunnel, runtime pin
  prompts/private.txt      global private-assistant instructions for gateway requests
  models/<model>.json      one file per model: download source, checksums, profiles
  local.json               optional, untracked: your overrides of app.json
src/
  HomeLlm.Core/
    Config/                app.json + local.json + model manifests
    Download/              resumable, SHA256-verified downloads
    Engine/                llama-server lifecycle, crash restarts, single-slot queue
    KvCache/               per-session snapshots on disk, LRU size cap
    Gateway/               gateway (:8089) and admin (:8090) endpoints
    Records/               SQLite records, sampler
    Processes/             child processes, job object, RAM and VRAM
    Tunnel/                cloudflared
  HomeLlm.App/             tray app and WebView2 host (HomeLlm.exe)
  HomeLlm.Ui/              shared desktop/remote HTML, CSS and JS, embedded in both hosts
tests/
  HomeLlm.Core.Tests/
  FakeLlamaServer/         stand-in llama-server for lifecycle tests
data/                      untracked: models, runtime, kvcache, logs, state, homellm.db
dist/                      untracked: the published HomeLlm.exe
```

A profile is named `<model>/<profile>`, for example `qwen4-35b-a3b/vision-96k`.

## Quick start

```powershell
dotnet publish src/HomeLlm.App -c Release -o dist
```

This builds one file, `dist/HomeLlm.exe`; it needs the .NET 10 Desktop and ASP.NET Core runtimes.
Double-click it, pick a profile, press **Download**, then **Load**. Closing the window keeps it
running in the system tray; double-clicking `HomeLlm.exe` again brings the panel back to the front
(or automatically restarts the app if the existing instance is unresponsive; pass `--restart` or
use **Restart** in the tray menu to force a restart). Use **Quit** or the tray menu to stop
everything. Quit the app before publishing again, because Windows locks the running exe.

The exe finds `config/app.json` by walking up from its own folder, so keep `dist/` inside the
repository or set `HOMELLM_ROOT`.

## Profiles

| Profile | Context | Vision | Disk KV cache |
|---|---:|---|---|
| `qwen4-35b-a3b/vision-96k` (default) | 96K | yes, encoder on CPU | yes |
| `qwen4-35b-a3b/vision-28k` | 28K | yes, encoder on CPU | yes |
| `qwen4-35b-a3b-uncensored/vision-96k` | 96K | yes, encoder on CPU | yes |
| `qwen4-35b-a3b-uncensored/vision-28k` | 28K | yes, encoder on CPU | yes |
| `gemma4-26b-a4b/vision-128k` | 128K | yes, encoder on CPU | no |
| `gemma4-26b-a4b/vision-8k` | 8K | yes, encoder on CPU | yes |
| `gemma4-12b/vision-128k` | 128K | yes | no |
| `gemma4-12b/vision-16k` | 16K | yes | yes |
| `gemma4-12b/vision-32k` | 32K | yes | no |

The long-context profiles were checked on an RTX 5070 Ti 16GB with 32GB system RAM.
Qwen 96K keeps 14 MoE layers' expert weights on the CPU; Gemma 26B 128K keeps five.
This leaves more VRAM for context without changing the model or KV quantization.
See [context measurements and tradeoffs](docs/MODEL-CONTEXT.md) for the workload and results.

Gemma needs `--swa-full` for restored disk snapshots to be reused. Its long-context profiles
use the normal sliding window to keep memory bounded and disable disk KV caching. The
16K/8K profiles retain full-window SWA and disk caching for shorter conversations.
The 128K Gemma profiles are listed first, so bare model IDs and canonical slugs select them.

Both Qwen profiles handle text and images. New configurations default to `vision-96k`;
an explicitly selected `vision-28k` still uses 28K. An old `qwen4-35b-a3b/28k` default in local
settings continues to map to `vision-28k` when loading configuration.
The CPU image encoder stays loaded while the engine runs; processing text does not unload it.
Idle sleep is not enabled. llama.cpp's optional `--sleep-idle-seconds` unloads the whole model,
including its KV cache, and reloads it on the next request.

The Qwen profiles use the model's built-in MTP head for speculative decoding
(`--spec-type draft-mtp --spec-draft-n-max 1`). On an RTX 5070 Ti this lifts generation from about
80 to 87-100 tok/s for one user; drafting more than one token was slower, because the experts kept
on the CPU dominate verification. The draft state is saved and restored with the disk KV cache.

To add a model, add a file to `config/models/`. A profile's `args` are passed to `llama-server`
unchanged.

The separate **Qwen4 35B-A3B Uncensored (Kitani, Q3_K_M)** entry uses
[Bartowski's GGUF quantization](https://huggingface.co/bartowski/kitaniai_Qwen4-35B-A3B-Uncensored-GGUF)
of [Kitani's refusal-reduced checkpoint](https://huggingface.co/kitaniai/Qwen4-35B-A3B-Uncensored).
Its Q3_K_M weights are 29.72 GB and its F16 image projector is 0.90 GB; both are pinned and
SHA256 checked. It runs locally, with CPU/GPU weight offloading. Select its 96K or 28K profile
in the panel, or send the profile ID in the API's `model` field. The original Qwen remains
the default. The modification reduces refusals; it does not guarantee unrestricted responses.
The uncensored entry has no configured cloud reference price.

## API

The panel's **Auto** mode loads the model named by each agent request. Set `model` to an ID
from `/v1/models`, for example `qwen4-35b-a3b/vision-96k`; `auto` itself is not a model ID.
Bare model IDs and canonical slugs are also accepted. They use that model's configured default
profile, or its first declared profile. Omitting `model` captures the current profile, or the
default if none is loaded, when the request arrives.

All chat and call requests share one scheduler. It groups requests for the resident profile,
then switches to the oldest competing queue. Defaults under `engine.scheduling` are
`batchSeconds: 120`, `fairnessSeconds: 180`, and `switchIdleSeconds: 5`. New same-model arrivals
do not reset competing requests' deadlines. A switch waits for the active response and KV save;
these thresholds are not guaranteed start times. With no competing work, the model stays loaded.

Auto is enabled by `engine.autoLoad` (on in the bundled config) and waits for the first request
instead of eagerly loading a model. The panel and tray can switch modes and persist that preference.
Manual Load/Unload disables Auto. Manual mode serves only the loaded profile. Mode changes finish
the active response and reject queued requests with a retryable service error; clients can retry.
The panel shows active/next profiles, pending counts and oldest waits. Its chat selector fixes the
profile for each conversation; use New chat to choose another.

Queue limits retain `gateway.maxQueue` waiting requests plus one active/admitted request.
`gateway.queueTimeoutSeconds` includes model loading and stops timing out once inference starts.
Cancelled requests leave the queue, and a failed load fails the affected profile's queued batch.
Weights must already be downloaded. Streaming requests receive SSE comments while waiting;
errors after the first comment arrive as an SSE error object followed by `[DONE]`. Non-streaming
responses retain the existing whitespace keepalive behavior, so clients should also check JSON
error objects after a long wait. Client timeouts must allow queueing, loading and generation.

The gateway listens on `http://127.0.0.1:8089`. Every request needs
`Authorization: Bearer <key>`; get the key from **Connection** in the panel.

| Endpoint | Use |
|---|---|
| `POST /v1/chat/completions` | Agents. OpenAI format, including `tools` and `stream`. Non-streaming `usage` includes `prompt_tokens_details.cached_tokens`, `cost`, and `cost_details`. Thinking is off by default; `reasoning_effort` turns it on (`none` turns it off), and the model's `reasoningEfforts` maps each level to a template level (Qwen4: low→low, medium→high, high/xhigh/max→xhigh); unmapped levels use the template default. OpenRouter's `reasoning: {effort, enabled, max_tokens}` works too. While thinking, `thinking_budget_tokens` defaults to the smaller of half the context and 3/4 of `max_tokens`, so the answer always has room. Errors use the OpenAI shape (`message`, `type`, `param`, `code`); a prompt that is too long returns 400 with `code: "context_length_exceeded"` so clients can compact and retry. |
| `POST /v1/call` | One-shot: `{"prompt": "...", "system": "...", "thinking": "off", "max_tokens": 1024, "images": ["data:image/png;base64,..."]}` |
| `GET /v1/models`, `GET /v1/models/{id}` | Supported models and profiles in OpenAI + OpenRouter format (`context_length`, `architecture`, cloud `pricing`, `supported_parameters`, plus local `loaded`/`downloaded` status). Supports `?loaded=`, `?downloaded=`, `?output_modalities=`. |
| `GET /v1/usage` | Token and relative cloud cost usage summary (`prompt_tokens`, `prompt_tokens_details.cached_tokens`, `completion_tokens`, `total_tokens`, `cost`, `cost_details`, `usage_daily`/`usage_weekly`/`usage_monthly`, `limit: null`, per-model breakdown in `data`). Supports `?model=`, `?start_time=`, `?end_time=`. |
| `GET /v1/key` | OpenRouter-compatible key usage summary (`limit: null`, `limit_remaining: null`, `usage`, `usage_daily`, `usage_weekly`, `usage_monthly`). |
| `GET /health` | Engine readiness and active profile. |

For an OpenAI-compatible agent, set the base URL to `http://127.0.0.1:8089/v1` and the API key to
the gateway key. Usage counters are always persisted in `data/usage.db` (independent of `records.enabled`),
and cloud reference prices per million tokens are configured under `pricing` in each `config/models/<model>.json`.

## Remote monitor

Open `http://<model PC tailnet IP>:8089/monitor` in a browser. It uses the same host and port
as the API; replace the API's `/v1` suffix with `/monitor`. No extra Tailscale forwarding is
needed. On the model PC, **Connection → Remote monitor** copies the URL and the separate
**monitor key**. Paste that key into the monitor's Connect form. The key stays in page memory
until disconnect/reload; it is never placed in the URL or browser storage. The monitor key
is generated in `data/state/monitor_token` and cannot call inference or local admin endpoints.

The page refreshes every two seconds with model/Auto status, queues, RAM, VRAM, disk KV usage,
today/week/month usage, live token rates and recent request timings. It omits prompts, session
IDs, filesystem paths and upstream error details. Recent requests and live rates reset when
the app restarts; aggregate usage is persisted.

Desktop and remote use the same UI files in `src/HomeLlm.Ui`: the sidebar, Model, Dashboard,
Resources, theme switching, usage periods and graphs are shared. `remote.js` connects the browser
to the monitor API; the remote host hides Chat, Connection, Settings and local-only controls.
Authorization remains enforced by the server. The remote Model page provides Off and Restart;
KV session details remain available only on the model PC.

Remote controls are limited to:

- **Turn model Off**: finish the active response, reject queued work, disable Auto and unload
  the model. The app, Tailscale connection and monitor stay running. The Off latch persists in
  `data/state/remote_off`, so restarting the app or sending API requests cannot turn it back on.
  Use **Load** or enable **Auto** on the model PC to clear the latch (the local admin API also
  counts as local control).
- **Restart app**: allowed only while a model is Ready. Finish the active response and reject
  queued work, restart the whole HomeLlm app and its child model process, then restore the same
  profile and Auto/manual mode. It cannot select a different profile or start a stopped model.
  Off and Restart are serialized; an accepted restart rejects further controls with 409 until
  the new app starts. If model loading fails, inspect the local panel/logs.

Programmatic access uses `Authorization: Bearer <monitor key>`: `GET /monitor/status`,
`POST /monitor/off`, and `POST /monitor/restart` (202 accepted). Off can be repeated. Do not
automatically retry Restart after a connection failure: reconnect and inspect status first.
There is no remote On, Auto enable, model selection, download, cache deletion or app shutdown.
Keep the existing gateway key for inference clients and the admin token on the model PC.

## Disk KV cache

Send a session id as the `X-Session-Id` header or a `session_id` body field.

1. Before the request, that session's snapshot is restored if another request used the slot.
2. After the request, the slot is saved back to disk.
3. When the total exceeds `kvCache.maxGib`, the least recently used snapshots are deleted.

Requests without a session id are never saved. The cap is applied after each save, so usage can
briefly exceed it by one snapshot. Snapshots are tied to the profile, model checksum, context
size and runtime build. They contain your prompts in processed form; treat `data/kvcache` as
private.

Clear and individual deletion wait for the current request to finish saving before deleting its
snapshot. They also forget the corresponding in-memory session, so an in-flight request cannot
recreate that snapshot after the deletion completes. Later requests can create new snapshots.

Measured on an RTX 5070 Ti, 8.6K prompt tokens, after an engine restart:

| Profile | First prompt | After restore |
|---|---:|---:|
| `qwen4-35b-a3b/28k` (retired text-only profile) | 5.8 s | 0.36 s |

Earlier measurements on the same hardware (4.2K tokens on the 8K profiles): Qwen vision
3.5 s to 0.32 s, Gemma 26B 1.1 s to 0.17 s, Gemma 12B 16K 2.8 s to 0.06 s. Restoring sessions
that contain images has not been measured.

## Running for a long time

- If `llama-server` crashes, it is restarted up to `engine.maxRestarts` times per 10 minutes.
- A failed load is retried `engine.loadRetries` times. Qwen sometimes fails with a CUDA error
  during warmup; the cause is unknown and a retry has always worked so far.
- `llama-server` and `cloudflared` are tied to the app with a Windows job object: if the app is
  killed, they are killed too and no VRAM is left behind.
- Each start writes a new log in `data/logs`; the last `logs.keep` are kept.
- **Start with Windows** in the panel starts the app minimized to the tray at sign-in.

### Records

When `records.enabled` is `true` (off by default in `config/app.json`), the app records to a local
SQLite database, `data/homellm.db` (rows older than `records.keepDays` are deleted):

| Table | When | Main columns |
|---|---|---|
| `requests` | each `/v1/call` and `/v1/chat/completions` | status, wait, total, first chunk, tokens, prompt and generation timings, cache result |
| `samples` | every `records.sampleSeconds` | engine state, host private memory, handles, threads, GC heap, engine RAM, VRAM, system RAM, KV size |
| `events` | service `start`/`stop`; engine `load`, `ready`, `loadFailed`, `failed`, `crash`, `stopped`; `kvError`, `kvEvict`, `kvClear` | type and a JSON `data` column |

Times are Unix milliseconds in the `at` column. Prompts and outputs are never recorded; a session
id is stored as an 8-character hash. Upstream error bodies are returned to the caller but omitted
from recorded exception messages, which retain the HTTP status. A `start` without a preceding `stop` means the host itself
was killed or crashed. Any SQLite tool can open the file while the app runs.

## Tailscale (private access, no domain)

For your own devices, Tailscale is simpler than a tunnel: free, no domain, nothing public, and no
125-second limit. Install Tailscale on this PC and each client, sign in with the same account,
then forward the gateway into the tailnet:

```powershell
tailscale serve --bg --tcp=8089 tcp://127.0.0.1:8089
```

Clients use `http://<pc tailnet IP or name>:8089/v1` with the gateway key. The gateway still binds
only to `127.0.0.1`; `tailscale serve` forwards to it, and the setting survives reboots. Use
`--tcp`, not `--http`: HTTP mode routes by host name, so requests to the `100.x` address get 404.
Turn it off with `tailscale serve --tcp=8089 off`.

Only tailnet addresses (`100.64.0.0/10`) go through Tailscale; other traffic keeps its normal
route, including another VPN.

**With Surfshark on the same PC:** add `C:\Program Files\Tailscale\tailscaled.exe` to Surfshark's
Bypasser, then restart the service as administrator (`Restart-Service Tailscale`). Bypass rules
apply only to processes started afterwards. Without this, Tailscale shows the PC as offline and
`tailscale netcheck` reports no UDP and no DERP. Other programs on that PC still cannot reach
its own `100.x` address over IPv4 while Surfshark runs; remote clients are unaffected.

## Cloudflare Tunnel

Put `cloudflared.exe` in `data/runtime/cloudflared/` or on `PATH`.

**Named tunnel** (your own domain, recommended):

1. In Cloudflare Zero Trust, create a tunnel (Networks > Tunnels) and add a public hostname,
   for example `llm.example.com`, with service `http://127.0.0.1:8089`.
2. Save the tunnel token to `data/state/tunnel_token`, or set `HOMELLM_TUNNEL_TOKEN`.
3. Create a service token (Access > Service credentials), then a self-hosted Access application
   for the hostname with one policy: action **Service Auth**, include that service token.
4. Set `tunnel.hostname` in `config/local.json` so the panel shows it, then **Start tunnel**.

Clients then send three headers:

```
Authorization: Bearer <gateway key>
CF-Access-Client-Id: <service token id>
CF-Access-Client-Secret: <service token secret>
```

Cloudflare rejects requests without the Access headers before they reach this PC; the gateway
still checks the bearer key. The Zero Trust free plan covers this; only the domain costs money.

**Quick tunnel** (testing only): set `tunnel.mode` to `"quick"`. The URL changes on every start
and there is no Access protection, only the gateway key.

Cloudflare returns error 524 if no byte of a response arrives within about 125 seconds.
Streaming responses send their first chunk as soon as generation starts. For `/v1/call` and
non-streaming chat, the gateway sends a space every `gateway.keepAliveSeconds` (default 20)
until the result is ready; leading whitespace is valid JSON, so clients parse it unchanged. If
the request fails after a space was sent, the status stays 200 and the body is the usual
`{"error": {...}}` object.

## Configuration

Put machine-specific settings in `config/local.json`; it is merged over `config/app.json`:

```json
{
  "paths": { "models": "D:/llm/models", "kvCache": "D:/llm/kvcache" },
  "kvCache": { "maxGib": 20 },
  "engine": { "autoStart": true }
}
```

`gateway.systemPromptFile` defaults to `config/prompts/private.txt`, resolved relative to the
repository root (absolute paths and environment variables also work). The gateway loads this UTF-8
file at app startup and prepends its instructions to chat and one-shot requests, including streaming.
Existing client system instructions, images and tools are preserved; the model keeps its native
chat template. Edit the file and restart HomeLlm to apply changes. A configured file that is missing
stops startup instead of silently omitting the instructions. Set `"gateway": { "systemPromptFile": null }`
in `config/local.json` to disable it.

The supplied instructions support processing the owner's provided documents and writing explicitly
fictional stories from them. They guide the existing model and do not guarantee the removal of all
refusals. No additional model or adapter is required.

Streaming traffic uses cumulative `timings.predicted_n` from `timings_per_token`, reconciled with
the final token usage. Role and end-of-stream chunks do not count as tokens. The newest graph bucket
represents the current second.

## Security

- All servers bind to `127.0.0.1`.
- Never point a tunnel at port 8090 (admin) or 8088 (`llama-server`).
- Keys are generated into `data/state` on first use.
- Everyone holding the gateway key can use any session id. This is a single-owner design, not
  multi-user isolation.

## Admin API

`http://127.0.0.1:8090`, bearer token in `data/state/admin_token`. For scripts; the panel does not need it.

| Endpoint | Action |
|---|---|
| `GET /admin/status` | Engine, KV cache, tunnel, RAM and VRAM, profiles |
| `POST /admin/engine/start` `{"profile": "qwen4-35b-a3b/vision-96k"}` | Enter Manual mode and load the profile after the active response finishes |
| `POST /admin/engine/auto` `{"enabled": true}` | Toggle Auto scheduling; admin changes affect the running instance |
| `POST /admin/engine/stop` | Unload |
| `POST /admin/kv/clear` | Delete all snapshots |
| `POST /admin/tunnel/start`, `/admin/tunnel/stop` | Control cloudflared |
| `POST /admin/tailscale/start`, `/admin/tailscale/stop` | Control Tailscale TCP serve |
| `POST /admin/shutdown` | Stop everything |

## Tests

```powershell
dotnet test
node --test tests/ui/*.test.cjs
```

The tests use a fake `llama-server` and need no model. `EngineLifecycleTests` start the fake as a
real child process to cover loading, load retries, crash restarts and the restart limit.

## Model licences

Model weights are downloaded from Hugging Face and are not part of this repository. Check each
model's licence before use.
