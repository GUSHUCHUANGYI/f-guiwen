# F归文 · Illustrator 文字助手

古树创意的 Windows Illustrator 文字工具。当前源码版本 **0.1.7.22**，与安装版 18 / Agent 版 18 对应。

- 翻译文字：使用本地翻译模型，将选中文字翻译成英文。
- 提取文字：离线 OCR 识别选中的图片，生成可编辑文字。
- 合并文字：合并方向及变换一致的文字框。
- 化曲还文：优先读取随轮廓保存的文字记录；无记录时使用 OCR 和本机字体匹配。

长按右侧小键盘 1 约 0.7 秒打开或收起面板，双击面具切换功能页。识别结果、专用译名及复杂排版需要人工校对；没有原字体时不能保证完全还原。

## 环境

Windows 10/11 x64、Illustrator 2020 或更新版本。原发行版已实测 Windows 11 x64 + Illustrator 2024，其他组合需要自行验证。源码构建需要 .NET 8 SDK。

Illustrator、系统字体及第三方模型的使用权限需自行取得。此仓库不包含 Adobe 软件、商业字体、个人画稿、文字历史或用户配置。

## 从源码构建

在 Windows PowerShell 或 PowerShell 中，从仓库根目录运行：

```powershell
.\scripts\build.ps1
```

程序输出到 `artifacts\win-x64`。主程序可编译，但翻译和 OCR 还需要离线运行环境。仓库不在 Git 中保存约 1.1 GB 的翻译模型和 Python/.NET 运行库。

若已有本产品完整发行包，使用其运行目录准备依赖：

```powershell
.\scripts\prepare-runtime.ps1 -RuntimeSource 'C:\path\to\complete-runtime'
```

该脚本只复制 `runtime`、`models`、`licenses` 三个依赖目录，不复制用户历史、日志或安装配置。然后运行 `artifacts\win-x64\AI文字助手.exe`；运行时打开 Illustrator。

也可以按 [依赖说明](docs/OFFLINE-RUNTIME.md) 自行组装运行环境。模型及依赖保留各自许可，详见 [第三方说明](THIRD-PARTY-NOTICES.md)。

## 验证

```powershell
dotnet build .\src\TextTools\TextTools.csproj -c Release
# 准备完整离线依赖后，可只检查引擎，不修改 Illustrator 文档：
& '.\artifacts\win-x64\AI文字助手.exe' --verify-runtime --report '.\artifacts\runtime-check.json'
```

`src/TextTools` 包含 C# 界面与进程管理、Illustrator JSX 脚本、OCR/字体匹配 Python 工作进程及面板资源。

## 数据

文字、图片识别和翻译在本机进行；翻译引擎只监听回环地址。用户文字历史、字体索引和诊断日志保存在当前 Windows 用户目录。还文记录也可能随 AI 文件中的轮廓备注保存，分享源稿时应将其视为稿件内容。

## 开源许可

原创代码和随仓库提供的界面资源采用 [MIT License](LICENSE)。`pypdf.whl`、`fonttools.whl` 及离线第三方引擎/模型不改变原许可。MIT 允许他人修改、分发及商业使用，但不授予 Adobe 或第三方字体的使用权。

