# Auto model scheduling

## Objective

Agents choose the actual model using `request.model`. Auto mode owns loading and unloading on the single GPU; it does not choose a model based on prompt content. Every chat/call request passes through one scheduler in either Auto or Manual mode.

## Contract

- Accept an advertised profile ID, a model ID, or its canonical slug. A model ID/slug uses the configured default profile for that model, otherwise its first declared profile. Unknown IDs fail before entering the queue. Literal `auto` is not a model ID.
- A missing model captures the currently loaded profile, or the configured default, when the request arrives. Requests never silently change their chosen model while queued.
- Queues are FIFO within a profile. Auto mode prefers the resident profile until another profile has waited through a batch window (120 seconds), or reached the fairness threshold (180 seconds). New resident-model arrivals do not reset either deadline.
- With no resident-model work, allow a 5-second grace after the previous request finishes before switching. Fairness/batch deadlines override this grace. With no competing requests, retain the loaded model.
- Switching happens between complete requests, after KV saving. An active response is never interrupted to enforce fairness. Thresholds therefore do not promise a hard start-time bound.
- Reuse the existing per-profile disk KV scopes. No KV state is transferred between models. Agents send the full conversation as before.
- Queue size and waiting timeout retain the gateway settings. Waiting includes model loading; the queue timeout ends when inference starts. Cancellation removes queued requests immediately; cancellation during loading stops that request's load before the worker advances. A failed load fails that profile's queued batch, allowing other profiles to proceed.
- Manual mode uses FIFO and serves only the resident profile. Auto/Manual changes and manual load/unload wait for the active response, reject pending requests with a retryable service error, and serialize with inference. Unload disables Auto so the queue cannot immediately reload a model.
- Validate profile files before unloading a healthy model. Auto mode never downloads weights in response to a request.
- Admin status and the panel expose mode, active/next profile and per-profile pending counts/oldest waits. Mode/switch/failure events contain profile metadata, not prompt text.

## Implementation order

1. Add a testable scheduler with a single worker, clock injection and serialized lifecycle controls.
2. Integrate chat, streaming and call endpoints; test real fake-server switching and API errors.
3. Add the Auto/Manual control, queue status, persisted preference and chat model selection to the existing WebView2 panel.
4. Update documentation, run the full suite and publish the Windows app.

## Verification

Use xUnit in `tests/HomeLlm.Core.Tests`, including deterministic scheduling tests and child-process lifecycle integration. No new dependencies. Test grouping, fairness, grace, cancellation, bounded admission, timeout, failures, controls, named routing, streaming and KV isolation. Browser checks use an isolated local fixture.

```powershell
dotnet test --filter FullyQualifiedName~Scheduler --nologo
dotnet test --nologo
node --test tests/ui/format.test.cjs
dotnet publish src/HomeLlm.App -c Release -o dist
```

## Boundaries

Keep the existing C# style and plain HTML/CSS/JS. Preserve unrelated local changes, model files, usage history and disk caches. No prompt classification, cross-model cache conversion, mid-response preemption, automatic downloads or multi-GPU scheduling in this version.
