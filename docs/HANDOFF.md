# Handoff

Updated 2026-12-11.

## State

- The owner retired the uncensored trial on 2026-12-11 and requested the original
  Qwen model again. Both uncensored profiles and their model manifest are removed.
  Its Q3_K_M weights, F16 projector and verification markers are deleted from
  `data/models/qwen4-35b-a3b-uncensored/` (about 30.6 GB total).
  The current/default profile is the original `qwen4-35b-a3b/vision-96k`, in Manual
  mode; leave it running. Original weights, private settings and session data remain.
  External manifest changes require an app restart, without an executable rebuild.
  The earlier installation checkpoint `86e284d` and ignored evidence in
  `data/uncensored-install-20261211/` are historical; do not reinstall the retired
  model unless requested. The next use is panel Chat or the gateway with the
  original Qwen profile.
  Removal verification: 20 `ConfigTests` passed; the native JSON check over
  `config` checked four files with zero errors/warnings (local config ignored,
  private prompt text outside JSON coverage). Live `/v1/models` advertises no
  uncensored profiles, and original Qwen returned `391` for `17 * 23`.
  The retired weights directory is absent; 30,615,031,228 bytes were removed,
  including verification markers. Evidence is the ignored
  `data/uncensored-install-20261211/removal-verification.json`.
  Removal checkpoint `59ba441` is being shipped at the owner's explicit
  `mc-ship`/`mc-wrapup` request on `chore/model-context-balance`. The deployment
  target remains this local app; no PR, merge, CI/CD or executable replacement
  is required. Preserve the original Qwen 96K runtime during ship verification.
  Removal ship gate passed 135 .NET tests, 8 UI tests, four native JSON checks
  with zero errors/warnings, Release publish and the credential/whitespace scan.
  Release provenance trap: .NET embeds the Git revision in ProductVersion, so
  the removal revision's executable hash differs from the running `9952a9e` build.
  Application sources are unchanged; a controlled publish using the live build's
  SourceRevisionId reproduced its exact SHA256. This comparison changed no live
  executable. Evidence is the ignored `removal-ship-build-verification.json` in
  the trial evidence directory; temporary publish output was removed.

- Remote monitor ship checkpoint: `/monitor/` uses the exact shared desktop assets in
  `src/HomeLlm.Ui`. Remote credentials allow only status, model Off and whole-app Restart
  while a model is Ready. Off persists across app restarts until local Load/Auto On. The
  local Windows app is the deployment target; this repository has no GitHub Actions or
  automatic deployment workflow. Ship the current `chore/model-context-balance` branch;
  no merge to `main` or PR was requested. Keep the owner's running model and private data.
- Verification commands: `dotnet test tests/HomeLlm.Core.Tests --no-restore` (135 passed),
  `node --test tests/ui/*.test.cjs` (8 passed), Release `dotnet publish`, and `git diff --check`.
  Real browser checks cover 320/768/1024/1440px, authenticated live metrics, navigation,
  hidden local-only controls, theme switching and disconnect. Off and Restart were tested
  with isolated fake models; do not use those controls to clean up the owner's live model.
- Native-check disposition: the repo has no `checkignore.json`/`check.json`. An additional
  `maintainable-check check --root . --checks javascript,json --json` probe over UI, tests
  and config checked 9 files. New modules/tests and four JSON configs have 0 errors and
  one warning. C#, HTML and CSS are outside this checker's coverage; .NET build/tests and
  browser checks cover those boundaries. `config/local.json` was correctly Git-ignored.
  The shared renderer retains 21 `func-style` errors also present in the Git HEAD desktop
  renderer; no policy suppression or unrelated renderer refactor was added. Baseline vs
  current renderer metrics: 494 vs 508 source lines, maximum complexity 44 vs 52, maximum
  depth 3 vs 3. The added remote-state/profile guards account for the increased complexity.
  Remaining native warnings and disposition (all `src/HomeLlm.Ui/`):
  - `app.js:1` max-lines 508/300: one existing plain-script renderer, retained for UI reuse.
  - `app.js:104` complexity 11/10: existing render dispatcher; retained.
  - `app.js:124` complexity 52/10: existing model renderer plus remote control guards; retained.
  - `app.js:174` complexity 11/10: profile row renderer handles local and read-only variants.
  - `app.js:264` complexity 11/10: existing dashboard renderer; retained.
  - `app.js:299` complexity 14/10: existing recent-request row renderer; retained.
  - `app.js:324` complexity 22/10: resources renderer adds remote-safe KV totals/details.
  - `app.js:459` complexity 14/10: existing desktop chat validation; retained.
  - `app.js:485` complexity 20/10: existing desktop chat events; retained.
  - `app.js:522` max-depth 3/2: existing bounded RAM/VRAM history loop; retained.
  - `remote.js:74` complexity 11/10: two allowlisted actions, confirmation and failure handling;
    kept together as one small remote action lifecycle.

- Earlier context-profile checkpoint `bd887ff` added the balanced profiles. A real gateway request with 90,221 prompt tokens returned the calibration code `X9P7K2` in about 45 seconds; the API advertised 98,304 context tokens and `local.loaded: true`. Local evidence is `data/context-balance-20261210/reopen-96k-test.json`. The current loaded profile is the original Qwen 96K profile recorded above; do not treat the app or its child engine as a disposable test server.
- OpenCode runs on another computer. This session did not modify its configuration. HomeLlm already advertises per-profile `context_length` and per-request usage; an OpenCode custom-provider model should use the selected profile's limit (Qwen 96K: 98,304), with compaction enabled. CPU/GPU performance estimates discussed in chat are not full-GPU measurements.
- Auto scheduling is implemented by `Engine/ModelScheduler.cs`, shared by chat, streaming and call requests. Agents specify an actual `model` (advertised profile, model ID or canonical slug); there is no prompt-based routing and no literal `auto` model. `engine.autoLoad` defaults on in the bundled config. Manual controls and shutdown serialize with the scheduler; direct engine slot calls remain a low-level testing/runtime boundary.
- `engine.scheduling` defaults: 120-second batch, 180-second fairness threshold, 5-second switch grace. The single worker finishes active responses and saves KV before switching. Per-profile FIFO queues, cancellation, queue/load deadlines and load-failure batch rejection are covered by scheduler tests. The production clock uses monotonic elapsed time. Status exposes active/next profiles and per-profile queue counts/waits; lifecycle events go through the existing records path. See `docs/AUTO-SCHEDULER.md` for the contract.
- Auto/Manual is available in the panel and tray, with its preference persisted to `config/local.json`. Manual Load/Unload disables Auto; Auto waits for API demand at startup. Panel chat sends an actual selected model ID, fixes it per conversation, can start from an unloaded engine in Auto mode, and reports SSE error objects. Streaming queue waits send SSE comments before inference; failure after headers is represented in an error event.
- Real child-process tests cover switching profiles and returning to the original profile's disk KV cache without sharing another profile's snapshot. Scheduling tests use a gated runtime/clock to cover ordering and fairness. Browser checks cover mode controls, queue display, unloaded Auto chat, conversation pinning, errors and responsive layout.
- Live Auto-mode switching was verified on the RTX 5070 Ti through `/v1/chat/completions`: Qwen `vision-28k` → Gemma 26B `vision-8k` → Qwen `vision-28k`, with each response identifying the requested profile. These smoke requests used two-token replies and no session ID; disk KV isolation is covered separately by the child-process test. The full .NET suite passes 96 tests, plus 3 JavaScript currency tests.
- Long-context defaults are Qwen `vision-96k` (global default, 14 CPU MoE layers, disk KV cache), Gemma 26B `vision-128k` (five CPU MoE layers, normal SWA, no disk cache), and Gemma 12B `vision-128k` (normal SWA, no disk cache). Bare Gemma IDs select the first profile, now 128K. Existing profiles and their arguments/cache scopes remain unchanged; the legacy text-only Qwen default still maps to `vision-28k`. See [MODEL-CONTEXT.md](MODEL-CONTEXT.md) for measurements, workload and limitations.
- All three selected profiles passed an image-color check and three-code retrieval from nearly full synthetic prompts (Qwen 96,256 tokens; Gemmas 129,024). Qwen 96K also saved, erased and restored its slot/MTP state. Minimum free VRAM observed was 1,140/1,015/3,113 MiB for Qwen/Gemma26/Gemma12. These are capacity checks, not broad quality benchmarks or automatic memory fitting.
- Context-profile regression checks: `dotnet test --verbosity minimal --blame-hang-timeout 60s` passed 96 tests; `node --test tests/ui/format.test.cjs` passed three. The native JSON checker passed all four config files. The existing `dist/HomeLlm.exe` advertised all seven profiles, loaded Qwen 96K and answered `READY` through the gateway using the canonical model alias; it was shut down after the smoke test. No application rebuild is needed for these external JSON changes. The alias unit test uses zero switch grace because its fixed clock does not advance; time-based scheduling behavior remains covered separately.
- The CPU image encoder stays loaded until the engine is unloaded; no image request means no image encoding work, not automatic memory release. No idle sleep is configured. In pinned llama.cpp b13004, `--sleep-idle-seconds` defaults to disabled and, when enabled, unloads the entire model and associated KV memory (see `tools/server/README.md`, “Sleeping on Idle”).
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

- `PanelForm` hosts WebView2. Desktop and remote share `src/HomeLlm.Ui/` (plain HTML, CSS, JS, no build step). Both projects embed those same assets; WebView2 serves them from `https://homellm.ui/`, and the gateway from `/monitor/`. Navigation away from the WebView2 origin is blocked. `remote.js` is inactive in WebView2; in a browser it adapts the public monitor data for the shared renderer and allows only Off and guarded Restart.
- The page and C# talk only through WebView2 web messages: the page sends `{cmd: ...}`; `TrayContext` refreshes every second and `PanelForm` posts a `status` snapshot built by `UiSnapshot` (only while the window is visible). No HTTP port is involved.
- Chat in the panel goes through the normal gateway (`ChatProxy`, streaming), so it shows up on the Dashboard and in usage like any client. Each chat has its own `session_id`, so follow-ups use the KV cache.
- The panel follows the `projteam-openrouter-proxy` UI's neutral surfaces, indigo accents, labelled sidebar, cards and period controls; light is the default for new preferences, and dark/system themes remain available.
- Dashboard usage combines every model into Today / Week / Month totals, without a model breakdown. `UsageStore.SummarizePeriods` uses local calendar boundaries (Monday starts the week); `UiSnapshot` sends only aggregate counters to the panel. API usage still includes its existing per-model data in USD.
- `ui/format.js` converts USD estimates to HKD at a fixed reference 7.80 rate and keeps small amounts visible. Dashboard cloud equivalent/cache savings and Resources savings all use it; this is a display estimate, not a live exchange-rate feed. Run its dependency-free tests with `node --test tests/ui/format.test.cjs` (Node 18+).
- Live tokens per second come from `TrafficMeter` (in memory, last 15 minutes): streaming requests enable `timings_per_token` and count increases in cumulative `timings.predicted_n`, with final usage filling any missing tokens. Role/finish chunks do not count as tokens. Prompt tokens and non-streamed output are spread over their measured time when a request finishes. The current second appears at the newest end of the graph.
- Settings write to `config/local.json` (comments in that file are not kept). KV cache, queue and records changes need a restart.
- WebView2 profile data is in `data/webview2`. DevTools are on only when a debugger is attached.

## Remote access: Tailscale

- Remote monitor uses the same gateway at `/monitor` with a separate `monitor_token` (copy it
  from the local panel's Connection tab). Only status, model Off and whole-app Restart are
  exposed. Restart requires a Ready model, waits for active work and resumes that same profile
  and Auto/manual mode. `data/state/remote_off` survives app restarts and blocks automatic
  startup/resume until local Load or Auto On clears it. The local admin API can also clear it.
  Monitor data omits paths, session IDs and upstream errors; the browser holds its key only
  in memory. See README's Remote monitor section for routes and behavior.
- Monitor verification: 135 .NET tests and 8 dependency-free UI tests pass. HTTP tests check that the remote host serves the exact shared desktop
  UI files. Node tests cover the remote adapter's command allowlist, data mapping, disconnect
  and inactivity in desktop hosts. Headless Edge verified the shared Dashboard/Resources/Model
  UI, local-only controls hidden, navigation guards, login failures, Off, blocked Restart after
  Off, disconnect and no JavaScript exceptions at 320/768/1024/1440px.
- The shared-UI Release is installed as `dist/HomeLlm.exe`. Live authenticated browser checks
  passed on all four widths, including Model/Resources navigation and theme switching. The
  previously loaded `qwen4-35b-a3b/vision-96k` profile and manual mode were restored. The monitor
  URL and key are unchanged. `dist/monitor-update/HomeLlm.exe` retains the previous monitor build.
- Initial monitor verification: 128 .NET tests and 3 UI format tests passed, including 23 monitor HTTP
  permission/action tests plus scheduler coverage for restart
  readiness, draining, control ordering, browser cancellation, persistence and resume. An
  isolated WinForms app built from the same sources with a fake llama-server changed its PID
  on remote Restart, restored the same model/Auto mode, and stayed Off across another app
  restart with `autoStart` enabled. The production app/model were left running. Headless Edge
  verified login failures, rendering at 320/768/1024/1440px, Off, disabled Restart after Off,
  disconnect and no JavaScript exceptions using synthetic data. Tailscale from another device
  was not retested for this feature.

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

- 80 .NET tests and 3 UI format tests pass, including lifecycle tests, keep-alive, upstream-error privacy (before and after response start), KV deletion during an active request, cumulative streaming token counts, current-second graph placement, and global instructions with client text/text-part system messages, images and tools.
- The 2026-12-07 Release was installed as `dist/HomeLlm.exe`, with `qwen4-35b-a3b/vision-28k` reloaded. Real gateway requests completed fictional stories from synthetic document text and a clearly marked sample document image, preserved a forced `lookup_test` tool call, and streamed per-token timings whose final count matched completion usage. No additional model was downloaded.
- `GET /v1/models`, `GET /v1/models/{id}`, `GET /v1/usage`, and `GET /v1/key`: verified live on `127.0.0.1:8089` with `dist/HomeLlm.exe` and `qwen4-35b-a3b/vision-28k` (cold, KV-cached multi-turn with `cached_tokens` and `cache_savings`, streaming SSE, and `/v1/call`).
- `qwen4-35b-a3b/vision-28k` (replaces `vision-8k`, `q4_0` KV, `--n-cpu-moe 12`, CPU image encoder): verified end to end through the gateway with 18.8K prompt tokens + PNG image (~2,118 t/s prompt, ~63.5 t/s gen, 15.2 / 15.9 GiB VRAM, 15.8 GiB model RAM).
- MTP speculative decoding on both Qwen profiles (`--spec-type draft-mtp --spec-draft-n-max 1`), measured 2026-12-06 with 512-token answers: raw llama-server 80 → 98 tok/s average (peaks 103, about 83% acceptance on mixed essay/code/explainer prompts); through the gateway on essays 87-89 tok/s. `--spec-draft-n-max 2` or 3 was slower or erratic (71-98). Fewer CPU MoE layers did not help (`--n-cpu-moe 10`: 74 tok/s; 8 does not fit next to about 2.3 GiB of desktop VRAM). Pinning threads to P-cores changed nothing. KV restore (including the 22 MiB draft state) and an image request on `vision-28k` work with MTP on. Gemma 26B-A4B reached about 88 tok/s and has no MTP head; Gemma 12B Q6_K about 67.
- The owner is the only user; one or two requests at a time is enough, so profiles stay at one slot and favour single-stream speed.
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
