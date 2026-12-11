# Local context balance

Measured on 2026-12-10 with llama.cpp b13004, one RTX 5070 Ti (16,303 MiB reported),
32GB system RAM, one inference slot, and eight CPU threads. No new weights or runtime
were downloaded. Context includes instructions, tools, conversation, images and generated output.

## Recommended profiles

The separate `qwen4-35b-a3b-uncensored` entry was verified on the same machine on
2026-12-11 with Bartowski's Q3_K_M quantization of Kitani's checkpoint and its F16
vision projector. Its `vision-96k` profile keeps 16 CPU MoE layers and requires
20 GiB free RAM before loading; `vision-28k` keeps 14 and requires 19 GiB.
Both passed a Traditional Chinese arithmetic response, a red-image check, native
slot save/erase/restore including MTP state, and three-code retrieval from prompts
of 96,256 and 26,624 tokens respectively, without truncation. GPU samples during
these checks retained at least 2,521 MiB free. These are capacity and smoke checks;
they do not establish reasoning quality or refusal behavior. The measurements in
the table below remain for the original checkpoints. Local evidence is in
`data/uncensored-install-20261211/`.

| Profile | Short generation | Long prompt processing | Minimum free VRAM observed | Disk KV cache |
|---|---:|---:|---:|---|
| `qwen4-35b-a3b/vision-96k` | 79.3 tok/s | 1,908 tok/s | 1,140 MiB | yes |
| `gemma4-26b-a4b/vision-128k` | 80.9 tok/s | 2,503 tok/s | 1,015 MiB | no |
| `gemma4-12b/vision-128k` | 63.4 tok/s | 1,785 tok/s | 3,113 MiB | no |

Qwen 96K is the default for general use and repeated conversations: its disk state survives
model switches and app restarts. It retains the existing IQ3 weights, q4 KV, MTP setting and
CPU vision encoder, with 14 CPU MoE layers instead of 12. The measured process peak working
set was about 17.2 GiB; its RAM admission threshold is 18.5 GiB free before loading.

Gemma 26B 128K retains IQ4_XS weights and q8 KV. Five CPU MoE layers instead of four leave
more GPU headroom. Gemma 12B 128K retains Q6_K weights, q8 KV and the GPU image encoder;
it offers the largest VRAM reserve of these configurations. Its lower generation speed
means a smaller parameter count does not imply a faster response than the MoE models.
The Gemma 12B runtime reported all 49/49 model layers offloaded to GPU, with about
787.5 MiB of CPU-mapped weight buffer remaining; the measured rate already uses that
GPU-offload configuration and is not an estimate of CPU expert offloading.

Both long-context Gemma profiles use their normal sliding attention window. Disk snapshot
reuse requires `--swa-full` in this runtime, which increases memory use, so disk KV caching
is disabled for these profiles. Existing Gemma 26B 8K and Gemma 12B 16K profiles retain it.
The existing Gemma 12B 32K and Qwen 28K profiles also remain addressable with unchanged arguments.
Bare Gemma model IDs select the new 128K profiles because those are declared first.

## Verification workload

- Cold model load, followed by the same home-automation design prompt with 256 generated tokens
  at temperature zero. The table's generation rates come from these short prompts.
- A generated solid-red image through `/v1/chat/completions`; all three answered red.
- A synthetic operations log containing three calibration codes at approximately 10%, 50%
  and 90% of the body. The Qwen prompt contained 96,256 tokens; each Gemma prompt contained
  129,024 tokens. All three returned all three codes without truncation.
- Qwen 96K slot save, erase and restore, including its MTP draft state.
- GPU memory sampled throughout loading, image processing, generation and the long prompt.
  Other desktop processes used approximately 0.8-1.1 GiB during the selected runs.

Prompt construction uses the native chat template and includes the model's required BOS
token. An initial Gemma 12B trial omitted BOS and produced invalid text; that trial is excluded.
This is a capacity and basic retrieval check, not a long-context reasoning benchmark.
Each selected configuration has one complete run; small throughput differences are within
ordinary run-to-run variation. The rates should not be interpreted as a model-quality ranking.
Memory reserve depends on other GPU applications, and these profiles do not resize automatically.

Local, untracked evidence is in `data/context-balance-20261210/`: `results.json`, per-run
server logs and memory samples, plus `gateway-smoke.json`. The earlier capacity-only
Qwen runs are in `data/context-probe-20261210/`.

## Alternatives examined

Qwen 128K with the original CPU split processed a 129,024-token synthetic prompt, but free
VRAM fell to roughly 238 MiB during processing. It is not a recommended profile. Qwen 96K
with 12 or 13 CPU MoE layers passed the retrieval/image checks but left only 583/787 MiB
minimum free VRAM; 14 layers traded a small throughput difference for 1,140 MiB headroom.
Gemma 26B 128K with four CPU MoE layers generated about 88-90 tok/s but left only 684 MiB
minimum free during the complete test. Five layers left 1,015 MiB at about 81 tok/s.

## Capacity is architecture-dependent

The GPU does not hold a complete copy of the model for every context token. Quantized weights
are split between CPU RAM and VRAM; additional context mostly consumes attention state and
workspace. Qwen uses a mixture of Gated DeltaNet and sparse attention. At 96K, the earlier
runtime log reported 540 MiB for the main KV cache and 135 MiB for the indexer cache, with
recurrent state, MTP state and compute buffers accounted separately. Gemma uses mostly
sliding-attention layers plus a smaller set of full-attention layers.

The upstream model limits are 1,048,576 tokens for Qwen and 262,144 for both Gemmas; these are
architecture limits, not a promise that this machine can serve those sizes. See the
[Qwen model card](https://huggingface.co/Qwen/Qwen4-35B-A3B),
[Gemma 12B config](https://huggingface.co/google/gemma-4-12B-it/raw/main/config.json) and
[Gemma 26B config](https://huggingface.co/google/gemma-4-26B-A4B-it/raw/main/config.json).

Claude runs on its provider's infrastructure. Its advertised 200K or 1M windows depend on
the Claude model and do not establish what a local GPU can fit, or whether a local model
can reason as well over that input. See [Claude context windows](https://platform.claude.com/docs/en/build-with-claude/context-windows).
