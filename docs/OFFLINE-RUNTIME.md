# 离线运行环境

主程序按照自身运行目录查找以下内容：

```text
AI文字助手.exe
assets/
  host.jsx
  host-edit.jsx
  ocr_worker.py
  outline_worker.py
  vector_input.py
  pypdf.whl
  fonttools.whl
  panel21/
runtime/
  python/python.exe
  packages/rapidocr/...
  llama/llama-server.exe
models/
  Hy-MT2-1.8B-Q4_K_M.gguf
licenses/
```

推荐用完整发行包运行目录作为 `scripts/prepare-runtime.ps1` 的输入，避免遗漏原生 DLL、OCR 模型或 Python 依赖。该步骤不会安装开机启动，也不会替换原安装目录。

自行组装时：

1. 使用 Windows x64 Python 3.12.10 嵌入式发行版，放到 `runtime/python`；配置其 `python312._pth`，让它能导入 `../packages`。
2. 用 Python 3.12 将 `requirements-ocr.txt` 中的版本及其依赖安装到 `runtime/packages`。原发行包的精确依赖版本见 `runtime-packages.lock.txt`。这些是发行环境记录，首次组装仍需验证轮子与 CPU 的兼容性。
3. 确保 RapidOCR 的 models 目录包含 `MODEL-SOURCES.json` 中列出的三个 ONNX 模型。不要把其他来源的同名模型当作等价文件。
4. 从 [llama.cpp b11415](https://github.com/ggml-org/llama.cpp/releases/tag/b11415) 获取 Windows x64 CPU 运行包，完整放到 `runtime/llama`。只拷贝 EXE 不够，其依赖 DLL 也要保留。
5. 从 [官方模型仓库](https://huggingface.co/tencent/Hy-MT2-1.8B-GGUF/tree/a0c709d9fac510f2c807aa3af52872340dc37a4a) 获取 `Hy-MT2-1.8B-Q4_K_M.gguf`，按 `MODEL-SOURCES.json` 校验字节数与 SHA256。
6. 保留第三方许可。原生依赖可能需要 Microsoft Visual C++ x64 运行库，请使用 Microsoft 官方发行版。
7. 运行 README 中的 `--verify-runtime`，再在自己的测试文档中检查翻译、提取、合并和还文。不要直接在唯一原稿上测试。

此源码仓库不自动下载模型、不改系统安全策略、不安装字体，也不登记开机任务。以上环境布局与现有主程序一致。

