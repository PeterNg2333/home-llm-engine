# Handoff

Updated 2026-12-06.

## State

- .NET 10 solution `HomeLlm.slnx`: `HomeLlm.Core`, `HomeLlm.App` (WinForms tray app), `HomeLlm.Cli` (`homellm`), tests and a fake `llama-server`.
- The engine is llama.cpp `llama-server` (C++/CUDA) run as a child process; there is no Python.
- Records (requests, samples, engine events) go to SQLite at `data/homellm.db`; `homellm report` summarises them and `homellm soak` generates mixed traffic.
- The Python prototype was replaced; no Python is needed.
- No LICENSE, on purpose: contributions are not accepted.
- Source code has no comments by choice; explanations live in the README and this file.

## Verified on an RTX 5070 Ti 16 GB, 32 GiB RAM

- 28 tests pass, including lifecycle tests that crash a fake `llama-server` process.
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

- Cloudflare Tunnel has never been started (no token configured).
- KV restore for sessions that contain images.
- A full model download from Hugging Face.
- In the .NET version only `qwen4-35b-a3b/28k` and `gemma4-26b-a4b/vision-8k` were loaded; the other profiles were measured with the earlier prototype.
- Runs longer than 10 minutes (the soak has not been run for hours yet).

## Known issues

- Qwen sometimes fails during warmup with a CUDA error. The cause is unknown; the automatic load retry has always recovered so far.
- `gemma4-12b/vision-32k` runs without the disk KV cache, because `--swa-full` at 32K overflows 16 GB of VRAM.
- After **Clear**, the panel still shows the previous `last:` cache result until the next request.

## Possible next steps (not started)

1. Set up a named Cloudflare tunnel with an Access service token, then test streaming and the 125 s first-byte limit through it.
2. Run `homellm soak --hours 8 --workers 2`, then `homellm report --hours 8`.
3. Add streaming or a keep-alive to `/v1/call` so long calls survive the tunnel's 125 s limit.
4. Test KV restore with image sessions.
