# Handoff

Updated 2026-12-07.

## State

- .NET 10 solution `HomeLlm.slnx`: `HomeLlm.Core`, `HomeLlm.App` (WinForms tray app hosting a WebView2 panel, published as one file `dist/HomeLlm.exe`), tests and a fake `llama-server`. Re-launching `HomeLlm.exe` wakes and focuses the existing panel (auto-restarting if the old instance does not respond); `--restart` and the tray **Restart** menu item force a clean restart.
- The engine is llama.cpp `llama-server` (C++/CUDA) run as a child process; there is no Python.
- Records (requests, samples, engine events) go to SQLite at `data/homellm.db` when `records.enabled` is `true` (off by default in `config/app.json`); open it with any SQLite tool.
- Token and relative cloud cost counters are always recorded to SQLite at `data/usage.db` (independent of `records.enabled`) and served via `GET /v1/usage` and `GET /v1/key`. Supported models/profiles with OpenAI + OpenRouter metadata and cloud reference pricing (`config/models/*.json`) are served via `GET /v1/models` and `GET /v1/models/{id}` even while the engine is stopped.
- The Python prototype was replaced; no Python is needed.
- No LICENSE, on purpose: contributions are not accepted.
- The command line (`homellm.exe`, with `report` and `soak`) was removed on 2026-12-06; the owner only wants the app.
- Source code has no comments by choice; explanations live in the README and this file.
- `gateway.systemPromptFile` defaults to `config/prompts/private.txt`. `HomeConfig` loads the UTF-8 instructions at startup; the gateway applies them to chat, streaming and one-shot requests while preserving client system instructions, images, tools and the model's native template. Set the file setting to null in `config/local.json` to disable it. Missing configured files fail configuration loading. The supplied instructions support the owner's document processing and fictional stories; they do not guarantee that all refusals disappear.

## Thinking and errors

- Profiles start llama-server with `--reasoning off`. The Qwen4 template raises "Conflicting thinking settings" if `reasoning_effort` arrives while `enable_thinking` is false, and only knows `off`, `low`, `high` (its default) and `xhigh`. The gateway therefore turns on `enable_thinking` whenever `reasoning_effort` or OpenRouter's `reasoning` object is present, and maps levels through `reasoningEfforts` in the model JSON (Qwen4: low→low, medium→high, high/xhigh/max→xhigh). Gemma's template has no effort levels, so it only gets `enable_thinking`.
- While thinking, the gateway sets llama-server's per-request `thinking_budget_tokens` (from `reasoning.max_tokens`, else the smaller of half the context and 3/4 of `max_tokens`), so the answer always has room.
- Errors use the OpenAI shape. A llama-server `exceed_context_size_error` becomes 400 with `code: "context_length_exceeded"` and OpenAI's "maximum context length" wording, so clients can compact and retry. Compaction itself is the client's job.
- `LlamaException.Message` contains the upstream HTTP status only; the raw body remains available for the caller-facing response but does not enter request records or KV error events through exception messages.
- KV Clear and individual deletion share the inference slot semaphore. They wait until the active request finishes saving, then delete and forget the session; Clear also resets `LastCache`.

## Panel

- `PanelForm` hosts WebView2. The UI lives in `src/HomeLlm.App/ui/` (plain HTML, CSS, JS, no build step) and is embedded in the exe, served from `https://homellm.ui/`. Navigation away from that origin is blocked.
- The page and C# talk only through WebView2 web messages: the page sends `{cmd: ...}`; `TrayContext` refreshes every second and `PanelForm` posts a `status` snapshot built by `UiSnapshot` (only while the window is visible). No HTTP port is involved.
- Chat in the panel goes through the normal gateway (`ChatProxy`, streaming), so it shows up on the Dashboard and in usage like any client. Each chat has its own `session_id`, so follow-ups use the KV cache.
- Live tokens per second come from `TrafficMeter` (in memory, last 15 minutes): streaming requests enable `timings_per_token` and count increases in cumulative `timings.predicted_n`, with final usage filling any missing tokens. Role/finish chunks do not count as tokens. Prompt tokens and non-streamed output are spread over their measured time when a request finishes. The current second appears at the newest end of the graph.
- Settings write to `config/local.json` (comments in that file are not kept). KV cache, queue and records changes need a restart.
- WebView2 profile data is in `data/webview2`. DevTools are on only when a debugger is attached.

## Remote access: Tailscale

- Clients reach the gateway over Tailscale, not a Cloudflare tunnel: free, no domain, nothing public.
- On the model PC: `tailscale serve --bg --tcp=8089 tcp://127.0.0.1:8089`. Tailscale stores this
  setting and keeps it across reboots. The gateway still binds only to `127.0.0.1`.
- Clients use `http://<model PC tailnet IP>:8089/v1` with the gateway key.
- Use `--tcp`. `--http` routes by host name, so requests to the `100.x` IP get Tailscale's 404.
- Surfshark runs on both Windows PCs. It needs two bypass entries:
  - Model PC: bypass app `C:\Program Files\Tailscale\tailscaled.exe`, then
    `Restart-Service Tailscale` as administrator. Bypass applies only to processes started
    afterwards. Without it the PC shows as offline and `tailscale netcheck` reports no UDP and no
    DERP.
  - Each client PC: bypass IP `<model PC tailnet IP>`. Surfshark rejects CIDR ranges such as
    `100.64.0.0/10`. Without it, ordinary apps on the client fail at once with
    "Unable to connect" (ping status 11050).
- While Surfshark runs, programs on the model PC cannot reach its own `100.x` IPv4 address. Test
  locally over the tailnet IPv6 address or `127.0.0.1` instead.
- The panel and tray menu now show and toggle `tailscale serve` directly (with a Copy URL button and `/admin/tailscale/start`, `/admin/tailscale/stop`). The Cloudflare tunnel code and `/admin/tunnel/*` remain in core, unused. Cloudflare Access needs a paid domain, and quick tunnels do not support SSE.

## Verified on an RTX 5070 Ti 16 GB, 32 GiB RAM

- 76 .NET tests pass, including lifecycle tests, keep-alive, upstream-error privacy (before and after response start), KV deletion during an active request, cumulative streaming token counts, current-second graph placement, and global instructions with client text/text-part system messages, images and tools.
- `GET /v1/models`, `GET /v1/models/{id}`, `GET /v1/usage`, and `GET /v1/key`: verified live on `127.0.0.1:8089` with `dist/HomeLlm.exe` and `qwen4-35b-a3b/vision-28k` (cold, KV-cached multi-turn with `cached_tokens` and `cache_savings`, streaming SSE, and `/v1/call`).
- `qwen4-35b-a3b/vision-28k` (replaces `vision-8k`, `q4_0` KV, `--n-cpu-moe 12`, CPU image encoder): verified end to end through the gateway with 18.8K prompt tokens + PNG image (~2,118 t/s prompt, ~63.5 t/s gen, 15.2 / 15.9 GiB VRAM, 15.8 GiB model RAM).
- Tailscale with Surfshark connected on both PCs: a second Windows PC got `/health` and a `/v1/call` answer through the tailnet.
- Keep-alive: a 2,000-token `/v1/call` sent its first byte (a space) at 20 s and finished at 24.7 s with valid JSON, locally and through `tailscale serve`.
- A 9-minute soak with two workers (with the removed CLI): 164 requests, all 200, no memory growth; KV restore 1.9 s to 0.18 s for the shared-notes sessions.
- `qwen4-35b-a3b/28k`: KV restore after an engine restart cut prompt processing for 8.6K tokens from 5.8 s to 0.36 s, with the correct answer.
- Agent streaming with a tool call, and `/v1/call`, work through the gateway.
- Thinking on `qwen4-35b-a3b/vision-28k` through the gateway: `reasoning_effort` none/low/medium/high and `reasoning: {enabled: false}` behave as mapped; streaming keeps `reasoning_content` and `content` in separate chunks; `reasoning.max_tokens: 200` stopped thinking early and the answer finished; a 32K-token prompt returned 400 `context_length_exceeded`.
- Killing `llama-server` triggers an automatic restart; the session still restores afterwards.
- Force-killing the host process also ends `llama-server` (job object) and frees VRAM.
- Private RAM of the app with a model loaded: 21 MB.
- Panel driven end to end with `gemma4-26b-a4b/vision-8k`: select, Load, KV Clear, tunnel error dialog, Copy URL, Unload, close to tray.
- `POST /admin/shutdown` closes the app and the model.
- Real network download with SHA256 check; existing model files verified by hash.

## Not verified

- Cloudflare Tunnel has never been started (no domain or token).
- Tailscale from a phone.
- KV restore for sessions that contain images.
- A full model download from Hugging Face.
- In the .NET version only `qwen4-35b-a3b/28k`, `qwen4-35b-a3b/vision-28k`, and `gemma4-26b-a4b/vision-8k` were loaded; the other profiles were measured with the earlier prototype.
- Runs longer than 10 minutes. With the CLI gone, a long run means leaving the app loaded and reading `data/homellm.db` afterwards.

## Known issues

- Qwen sometimes fails during warmup with a CUDA error. The cause is unknown; the automatic load retry has always recovered so far.
- `gemma4-12b/vision-32k` runs without the disk KV cache, because `--swa-full` at 32K overflows 16 GB of VRAM.
- Loading right after an unload can fail the free-RAM check (`minFreeRamGib`), because Windows has not yet released the old process's memory. Retrying a few seconds later works.

## Possible next steps (not started)

1. In the Tailscale admin console, pin the model PC's IPv4 and disable its key expiry, so it does not drop off after about 180 days.
2. Leave a model loaded for a day of normal use, then check `data/homellm.db` for crashes (`events`) and memory drift (`samples`).
3. Test KV restore with image sessions.
4. Only if a client cannot run Tailscale: a named Cloudflare tunnel with an Access service token (needs a domain).
