# home-llm-engine

Run a local LLM on one Windows PC and call it from your own apps and devices.

- **Download pipeline**: pinned llama.cpp build and model files, resumable, SHA256 verified.
- **Engine**: one model, one slot, requests queued. Restarts itself after a crash and retries a
  failed load.
- **Two endpoints**: OpenAI-compatible chat for agents (tools, streaming) and a simple one-shot call.
- **Disk KV cache**: each session's prompt state is saved to disk under a size cap and survives
  engine restarts.
- **Cloudflare Tunnel**: optional, and only ever points at the authenticated gateway.
- **Tray app**: WinForms panel to load models, watch RAM and VRAM, manage the KV cache and tunnel.

## Requirements

Windows x64, an NVIDIA GPU (CUDA 13.5 runtime), .NET 10 SDK. The profiles were tuned on an
RTX 5070 Ti 16 GB with 32 GiB RAM.

## Layout

```
config/
  app.json                 ports, KV cache size, tunnel, runtime pin
  models/<model>.json      one file per model: download source, checksums, profiles
  local.json               optional, untracked: your overrides of app.json
src/
  HomeLlm.Core/            config, download, engine, KV cache, gateway, tunnel
  HomeLlm.App/             tray app and panel (HomeLlm.exe)
  HomeLlm.Cli/             command line (homellm.exe)
tests/HomeLlm.Core.Tests/
data/                      untracked: models, runtime, kvcache, logs, state
```

A profile is named `<model>/<profile>`, for example `qwen4-35b-a3b/28k`.

## Quick start

```powershell
dotnet build -c Release
dotnet run --project src/HomeLlm.Cli -c Release -- download qwen4-35b-a3b/28k
dotnet run --project src/HomeLlm.App -c Release
```

In the panel, pick a profile and press **Load**. Closing the window keeps it running in the
system tray; use **Quit** or the tray menu to stop everything.

Without the UI:

```powershell
homellm serve qwen4-35b-a3b/28k       # foreground service, Ctrl+C to stop
homellm status
homellm call "Explain KV cache in two sentences" --session demo
homellm start gemma4-12b/vision-16k   # works against the app or serve
homellm stop
homellm shutdown
```

`homellm profiles` lists every profile and whether its files are downloaded.

## Profiles

| Profile | Context | Vision | Disk KV cache |
|---|---:|---|---|
| `qwen4-35b-a3b/28k` | 28K | no | yes |
| `qwen4-35b-a3b/vision-8k` | 8K | yes, encoder on CPU | yes |
| `gemma4-26b-a4b/vision-8k` | 8K | yes, encoder on CPU | yes |
| `gemma4-12b/vision-16k` | 16K | yes | yes |
| `gemma4-12b/vision-32k` | 32K | yes | no |

Gemma needs `--swa-full` for restored snapshots to be reused. At 32K that overflows 16 GB of
VRAM, so the 32K profile runs without the disk cache.

To add a model, add a file to `config/models/`. A profile's `args` are passed to `llama-server`
unchanged.

## API

The gateway listens on `http://127.0.0.1:8089`. Every request needs
`Authorization: Bearer <key>`; get the key with `homellm key` or **Copy API key** in the panel.

| Endpoint | Use |
|---|---|
| `POST /v1/chat/completions` | Agents. OpenAI format, including `tools` and `stream`. |
| `POST /v1/call` | One-shot: `{"prompt": "...", "system": "...", "thinking": "off", "max_tokens": 1024, "images": ["data:image/png;base64,..."]}` |
| `GET /v1/models`, `GET /health` | Discovery and readiness. |

For an OpenAI-compatible agent, set the base URL to `http://127.0.0.1:8089/v1` and the API key to
the gateway key.

## Disk KV cache

Send a session id as the `X-Session-Id` header or a `session_id` body field.

1. Before the request, that session's snapshot is restored if another request used the slot.
2. After the request, the slot is saved back to disk.
3. When the total exceeds `kvCache.maxGib`, the least recently used snapshots are deleted.

Requests without a session id are never saved. The cap is applied after each save, so usage can
briefly exceed it by one snapshot. Snapshots are tied to the profile, model checksum, context
size and runtime build. They contain your prompts in processed form; treat `data/kvcache` as
private.

Measured on an RTX 5070 Ti, 8.6K prompt tokens, after an engine restart:

| Profile | First prompt | After restore |
|---|---:|---:|
| `qwen4-35b-a3b/28k` | 5.8 s | 0.36 s |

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

## Cloudflare Tunnel

```powershell
homellm download --cloudflared
```

**Named tunnel** (your own domain, recommended):

1. Create a tunnel in the Cloudflare dashboard and add a public hostname with service
   `http://127.0.0.1:8089`.
2. Save the tunnel token to `data/state/tunnel_token`, or set `HOMELLM_TUNNEL_TOKEN`.
3. Protect the hostname with a Cloudflare Access service token.
4. Set `tunnel.hostname` in `config/local.json` so the panel shows it, then **Start tunnel**.

**Quick tunnel** (testing only): set `tunnel.mode` to `"quick"`. The URL changes on every start
and streaming responses are not supported.

Cloudflare returns error 524 if no response starts within about 125 seconds, so use
`stream: true` for long requests through a tunnel.

## Configuration

Put machine-specific settings in `config/local.json`; it is merged over `config/app.json`:

```json
{
  "paths": { "models": "D:/llm/models", "kvCache": "D:/llm/kvcache" },
  "kvCache": { "maxGib": 20 },
  "engine": { "autoStart": true }
}
```

## Security

- All servers bind to `127.0.0.1`.
- Never point a tunnel at port 8090 (admin) or 8088 (`llama-server`).
- Keys are generated into `data/state` on first use.
- Everyone holding the gateway key can use any session id. This is a single-owner design, not
  multi-user isolation.

## Admin API

`http://127.0.0.1:8090`, bearer token in `data/state/admin_token`. Used by `homellm`.

| Endpoint | Action |
|---|---|
| `GET /admin/status` | Engine, KV cache, tunnel, RAM and VRAM, profiles |
| `POST /admin/engine/start` `{"profile": "qwen4-35b-a3b/28k"}` | Begin loading |
| `POST /admin/engine/stop` | Unload |
| `POST /admin/kv/clear` | Delete all snapshots |
| `POST /admin/tunnel/start`, `/admin/tunnel/stop` | Control cloudflared |
| `POST /admin/shutdown` | Stop everything |

## Tests

```powershell
dotnet test
```

The tests use a fake `llama-server` and need no model.

## Model licences

Model weights are downloaded from Hugging Face and are not part of this repository. Check each
model's licence before use.
