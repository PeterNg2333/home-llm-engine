# Handoff

Updated 2026-12-06.

## State

- .NET 10 solution `HomeLlm.slnx`: `HomeLlm.Core`, `HomeLlm.App` (WinForms tray app), `HomeLlm.Cli` (`homellm`), tests and a fake `llama-server`.
- The engine is llama.cpp `llama-server` (C++/CUDA) run as a child process; there is no Python.
- Records (requests, samples, engine events) go to SQLite at `data/homellm.db`; `homellm report` summarises them and `homellm soak` generates mixed traffic.
- The Python prototype was replaced; no Python is needed.
- No LICENSE, on purpose: contributions are not accepted.
- Source code has no comments by choice; explanations live in the README and this file.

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
- The Cloudflare tunnel code is kept but unused. Cloudflare Access needs a paid domain, and quick
  tunnels do not support SSE.

## Verified on an RTX 5070 Ti 16 GB, 32 GiB RAM

- 31 tests pass, including lifecycle tests that crash a fake `llama-server` process and keep-alive tests.
- Tailscale with Surfshark connected on both PCs: a second Windows PC got `/health` and a `/v1/call` answer through the tailnet.
- Keep-alive: a 2,000-token `/v1/call` sent its first byte (a space) at 20 s and finished at 24.7 s with valid JSON, locally and through `tailscale serve`.
- A 9-minute soak with two workers: 164 requests, all 200, no memory growth; KV restore 1.9 s to 0.18 s for the shared-notes sessions.
- `qwen4-35b-a3b/28k`: KV restore after an engine restart cut prompt processing for 8.6K tokens from 5.8 s to 0.36 s, with the correct answer.
- Agent streaming with a tool call, and `/v1/call`, work through the gateway.
- Killing `llama-server` triggers an automatic restart; the session still restores afterwards.
- Force-killing the host process also ends `llama-server` (job object) and frees VRAM.
- Private RAM of the host with a model loaded: app 21 MB, CLI service 19 MB.
- Panel driven end to end with `gemma4-26b-a4b/vision-8k`: select, Load, KV Clear, tunnel error dialog, Copy URL, Unload, close to tray.
- `homellm shutdown` closes the app and the model.
- Real network download (cloudflared) with SHA256 check; existing model files verified by hash.

## Not verified

- Cloudflare Tunnel has never been started (no domain or token).
- Tailscale from a phone.
- KV restore for sessions that contain images.
- A full model download from Hugging Face.
- In the .NET version only `qwen4-35b-a3b/28k` and `gemma4-26b-a4b/vision-8k` were loaded; the other profiles were measured with the earlier prototype.
- Runs longer than 10 minutes (the soak has not been run for hours yet).

## Known issues

- Qwen sometimes fails during warmup with a CUDA error. The cause is unknown; the automatic load retry has always recovered so far.
- `gemma4-12b/vision-32k` runs without the disk KV cache, because `--swa-full` at 32K overflows 16 GB of VRAM.
- After **Clear**, the panel still shows the previous `last:` cache result until the next request.
- Loading right after an unload can fail the free-RAM check (`minFreeRamGib`), because Windows has not yet released the old process's memory. Retrying a few seconds later works.

## Possible next steps (not started)

1. In the Tailscale admin console, pin the model PC's IPv4 and disable its key expiry, so it does not drop off after about 180 days.
2. Run `homellm soak --hours 8 --workers 2`, then `homellm report --hours 8`.
3. Test KV restore with image sessions.
4. Only if a client cannot run Tailscale: a named Cloudflare tunnel with an Access service token (needs a domain).
