# M0 llama-server compatibility investigation

The manager probes the configured server with `--list-devices` before startup. It selects a CUDA, ROCm/HIP, or OpenVINO GPU from that executable's reported devices, preferring a discrete GPU over an OpenVINO iGPU and then the most free memory. For OpenVINO it sets `GGML_OPENVINO_DEVICE` on the router process, inherited by its model processes. CPU and NPU entries are excluded from automatic selection. If probing fails or finds no supported GPU, automatic selection uses the server's default device. Existing global and per-model GPU layer settings still apply, including zero layers. A matching server build and working GPU drivers are required; this does not install a backend. Multiple GPUs are not combined automatically.

Status: **M0 incomplete**. One supplied build has been inspected; the second build and model-dependent experiments remain pending.

## Supplied build: initial observations

On 2026-12-03, `D:\llamacpp\llama-server.exe` reported `1.1.0-dev`, build `12921`, commit `08dc1cea9`, Windows x86_64. The executable SHA-256 was `CC13947CEF900ED39EF2821888B34BBD0104227232D9A33314D2C43AF854E928`. This identifies the executable only; its accompanying DLLs were not hashed. It has not been established whether this is the current release.

Its help reports `-ngl` default `auto`, `-lm` / `--load-mode` default `auto`, `--spec-draft-n-max` default `3`, `--jinja` enabled and port `9931`. It explicitly says `--draft-max` has been removed. It lists `--sleep-idle-seconds` default `-1` and describes `-1` as disabled; do not assume the meaning of `0` without a runtime test. The old `-mmp`, `--no-mmap` and `-mlock` options were not found in the help output; that alone does not prove they are rejected.

An empty router was started with `--models-dir`, `--models-preset` and no `-m`, bound to `127.0.0.1:19931`. `/models` returned `{"data":[],"object":"list"}` and `/health` returned `{"status":"ok"}`. This only verifies startup and those two endpoints with no models; it does not verify preset model sections or loading. Reproduce with `./tools/smoke-empty-router.ps1 -ServerPath 'D:\llamacpp\llama-server.exe' -OutputDirectory 'test-results\m0\provided\router'`. The script terminates the test process when finished.

With `StartLux-Decision-v1.1-4B-Instant-Q4_K_M.gguf` and CPU-only settings, two preset sections pointing to the same file both appeared in `/models` as separate IDs. Loading `smoke-a` succeeded; `/props?model=smoke-a` reported `n_ctx: 2048`, matching the preset, and `/models` reported the model loaded with `n_ctx: 2048`. The load arguments reported zero GPU layers; this is not an independent GPU-memory measurement. The unload endpoint returned success, but the first immediate status read still showed `loaded`, so callers must poll for the state transition. This experiment does not establish the memory cost of loading both names. Raw local responses and logs are in `test-results/m0/provided/model-router/`.

With the same CPU-only model and `sleep-idle-seconds = 3`, after 10 seconds `/props` reported `is_sleeping: true` and `/models` reported `sleeping`, rather than `unloaded`. A separate `0` test returned success from the load request but did not reach the script's `loaded` condition during the observation; it was interrupted, so the meaning of `0` remains unconfirmed.

After the GPU environment was corrected, `--list-devices` reported `ROCm0: AMD Radeon(TM) 8060S Graphics (22393 MiB, 22242 MiB free)`. A repeat with `gpu-layers = all` loaded and later unloaded successfully; the child log reported a layer assigned to ROCm0, while warning that Flash Attention over K/V rows was assigned to CPU. After 10 seconds with the 3-second idle setting, `/props` and `/models` again reported sleeping. GPU memory and RSS before/after were not measured, so the extent of resource release is unknown. No llama-server processes remained after the test.

The supplied model directory contains single-file models and three model/mmproj pairs. No split or explicitly identified embedding model was found; the oversized/OOM case has not been established. Model files remain in their original directory and are not included in this repository.

## Collecting version evidence

Obtain a current llama-server build and a 2025 build, then run the following once per executable from the repository root. Use separate output directories to avoid overwriting evidence.

```powershell
./tools/collect-llama-compat.ps1 -ServerPath 'C:\path\to\llama-server.exe' -OutputDirectory 'test-results\m0\current'
./tools/collect-llama-compat.ps1 -ServerPath 'C:\path\to\old\llama-server.exe' -OutputDirectory 'test-results\m0\2025'
```

Record build identity and SHA-256 from the output. Check the full help output and verify runtime behavior before recording a conclusion. Do not record an absent option as proof of behavior without checking the binary.

| Check | Current build | 2025 build | Evidence / notes |
|---|---|---|---|
| Version and SHA-256 | Pending | Pending | `version.txt`, `metadata.txt` |
| Router and `--models-preset` support | Pending | Pending | Help and router smoke test |
| `-ngl` default | Pending | Pending | Help and runtime observation |
| `-mmp` / `--no-mmap` / `-mlock` vs `-lm` | Pending | Pending | Help and preset smoke test |
| `--draft-max` vs `--spec-draft-n-max` | Pending | Pending | Help and preset smoke test |
| `--jinja` default | Pending | Pending | Help and runtime observation |
| Default port | Pending | Pending | Help and actual listening port |
| `--sleep-idle-seconds` | Pending | Pending | RSS, GPU memory and model state before/after |

## Remaining M0 evidence

- T0.2: Record the preset, commands, versions and responses for `/health`, `/models`, `/models/load`, `/models/unload` and `/props?model=` with three model sections. Use loopback and disable proxies.
- T0.3: Measure process RSS, GPU memory and model state before and after idle; record timings and hardware.
- T0.4: Prepare single-file, split, multimodal, embedding and intentionally oversized test models; record paths and sizes without committing model weights.
- T0.5: Test two differently named preset sections pointing to the same model and record `/models` results and memory behavior.

M0 is complete only when all five tasks have written findings. The collector captures version and help text only; it does not run these experiments or establish parameter compatibility.
