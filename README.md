# MyLlamaCPP

MyLlamaCPP 是一个 Windows 桌面管理工具，支持通过 llama.cpp 运行本地 GGUF 模型，也支持通过 FastFlowLM 使用 NPU 进行模型推理。它提供模型库、服务管理、日志和系统托盘入口，方便在一处管理 GPU 和 NPU 推理服务。

## 功能

- 启动和停止本机 `llama-server` router，管理多个 GGUF 模型，查看模型状态并请求加载或卸载。
- 为模型配置参数并生成 router 预设；可读取服务报告的模型参数。修改预设后需要重启服务才能生效。
- 配置服务端口、模型加载数量和空闲行为，查看服务日志，通过系统托盘管理窗口和服务。
- 支持配置 CUDA、SYCL 多 GPU 服务程序路径。
- 可选配置 FastFlowLM：扫描 NPU 模型，并通过本机代理提供服务和空闲卸载。NPU 模型列表中的加载、卸载及参数配置按钮目前尚未接入。

## 环境要求

- Windows，项目的最低目标版本为 Windows 10 版本 1809（17763）。
- 开发构建需要 .NET 10 SDK、Windows SDK，以及支持 WinUI 3 和 Windows App SDK 的 Visual Studio 环境。项目引用 Windows App SDK 2.7。
- 使用 llama.cpp 功能需自行准备支持 router 模式的 `llama-server.exe` 和 GGUF 模型文件；GPU 加速还需要与所选构建对应的驱动和运行环境。
- 使用 NPU 功能需自行准备 FastFlowLM、兼容硬件及模型。

## 构建和运行

使用 Visual Studio 打开 `llamapanel.slnx`，将 `llamapanel` 设为启动项目，选择与电脑匹配的 x64、x86 或 ARM64 平台，恢复 NuGet 包后生成并运行。

也可以在 PowerShell 中构建 x64 版本：

```powershell
dotnet build llamapanel/llamapanel.csproj -c Debug -p:Platform=x64
```

项目包含 `win-x64`、`win-x86` 和 `win-arm64` 发布配置，可通过 Visual Studio 的发布功能选择目标平台。

## 快速开始

1. 在设置页选择 `llama-server.exe`，并填写 GGUF 模型目录。
2. 按需调整端口和模型加载限制，保存设置。默认服务端口为 `9931`。
3. 在模型配置页刷新模型库，按需设置模型名称和参数。
4. 启动服务。客户端连接 `http://127.0.0.1:9931/v1`（如果修改了端口，请使用新的端口），并使用模型列表中的名称调用模型。
5. 出现启动或加载问题时，查看应用内日志和本地日志文件。

## NPU 推理

Intel NPU 使用 OpenVINO Model Server (`ovms.exe`)，并需要 Intel NPU 驱动。在设置页的“NPU (Intel)”中选择 OVMS 程序和 OpenVINO IR 模型库目录，保存后在模型页的“NPU (Intel) 模型”查看和加载模型。模型库目录可以是单个模型目录，也可以包含多个模型子目录；模型需要 `config.json` 和 OpenVINO XML/BIN 文件。旧版 llama-server 配置需要重新选择 OVMS 和模型目录。

统一接口的 `/v1/models` 使用 Intel NPU 模型的显示名称，默认是目录名。可在模型列表中重命名或复制名称，不会改动模型目录；重命名后客户端应使用新名称。不同引擎的模型名称必须唯一，冲突时请修改其中一个模型名称。OVMS 随服务启动并常驻，按需加载模型，一次保留一个 Intel NPU 模型；切换后端或模型会释放之前的模型，但不会重启 OVMS。首次加载可能需要编译模型，耗时取决于模型和驱动。不同模型在 NPU 上的输出正确性需要单独验证。

“空闲卸载时间”设置 OVMS 的 `--idle_unload_timeout_seconds`，单位为秒，0 表示关闭。启用后模型按需加载；空闲时状态显示为“休眠中”，下一次推理会自动重新加载。该设置需要支持模型组空闲卸载的 OVMS 版本（已用 2026.5.1 测试），修改后重启服务生效。

文本嵌入模型通过 `/v1/embeddings` 调用，并在模型列表中标记为“文本嵌入”。带有 pooling 配置的 OpenVINO 模型会被识别为嵌入模型。OVMS 2026.5.1 在此 NPU 上的嵌入模型重载存在驱动错误，因此嵌入模型加入 permanent 组，不会自动空闲卸载；可以手动卸载或切换模型，但同一进程重新加载若失败，需要重启服务。输入最大长度使用 Intel NPU 默认上下文设置，设为 0 时为 512；文本数组在中转服务中逐条计算并合并结果。

Intel NPU 模型行的配置按钮可单独覆盖最大输入长度；嵌入模型还可覆盖 pooling 和超长截断，输入长度填 0 时继承全局设置。保存后重新加载模型生效，不会改写原始模型。OVMS 2026.5.1 在本机 NPU 上即使配置了截断也可能拒绝超长输入，请以实际响应为准。

GPU 的 GGUF 模型通过元数据和名称识别嵌入用途，启动时会为其启用 llama-server 的 embedding 模式。AMD FastFlowLM 模型通过模型元数据、目录名和 FLM 模型目录标签识别；统一接口会将显示名称映射回 FLM 的实际模型 tag。自动识别依赖模型元数据或名称，具体模型的运行能力仍取决于相应引擎版本。

### AMD NPU

MyLlamaCPP 可通过 FastFlowLM 使用兼容的 NPU 运行本地模型。请先安装 FastFlowLM 并准备兼容的模型和硬件，然后：

1. 在设置中选择 `flm.exe` 和 FastFlowLM 模型目录。
2. 按需设置代理端口、上下文长度、电源模式和空闲关闭时间，然后保存设置。
3. 启动 NPU 服务，在模型配置页刷新 NPU 模型列表，并使用列表中的名称调用模型。

本机代理默认监听 `127.0.0.1:52625`；修改相关设置后需要重启 NPU 服务。当前 NPU 模型列表中的加载、卸载和参数配置按钮尚未接入。

## 数据文件

应用数据默认保存在 `%LOCALAPPDATA%\LlamaManager`：

| 文件或目录 | 用途 |
| --- | --- |
| `settings.json` | 应用与服务设置 |
| `model-profiles.json` | 模型配置 |
| `presets.ini` | 生成的 llama-server 模型预设 |
| `logs/` | 服务日志 |

## 测试与兼容性

参数注册表及相关逻辑的测试程序可用以下命令运行：

```powershell
dotnet run --project tests/ParameterRegistry/ParameterRegistry.csproj
```

`tools/` 中有 router 冒烟测试和兼容性采集脚本；真实服务测试需要自行提供 `llama-server` 和模型。已记录的版本兼容性信息见 [兼容性矩阵](docs/compat-matrix.md)。

## 项目结构

```text
llamapanel/                     WinUI 3 应用
src/LlamaManager.Domain/        模型、设置和参数定义
src/LlamaManager.Core/          服务接口
src/LlamaManager.Infrastructure/ 存储、服务进程和 FastFlowLM 实现
src/LlamaManager.Interop/       Windows 平台互操作
tests/ParameterRegistry/        参数和相关逻辑测试程序
tools/                          冒烟测试及辅助脚本
docs/                           设计、兼容性和资源文档
```

`docs/README.md` 及其设计文档记录了早期的设计和开发计划，其中技术栈、工程结构及项目状态可能与当前实现不同；构建和使用请以当前代码及本文件为准。
