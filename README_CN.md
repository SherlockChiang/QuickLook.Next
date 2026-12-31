# Lumpeek

[项目网站](https://sherlockchiang.github.io/QuickLook.Next/) · [English](README.md)

**在 Windows 文件资源管理器中选中文件，按一下空格键，立即预览。**

[![最新版本](https://img.shields.io/github/v/release/SherlockChiang/QuickLook.Next?display_name=tag&sort=semver)](https://github.com/SherlockChiang/QuickLook.Next/releases/latest)
![Windows 10 和 11](https://img.shields.io/badge/Windows-10%20%7C%2011-0078D4?logo=windows)
![架构](https://img.shields.io/badge/architecture-x64-555555)
[![Microsoft Store](https://img.shields.io/badge/Microsoft%20Store-listing-107C10?logo=microsoft)](https://apps.microsoft.com/detail/9PM0XKBFJC6R)

Microsoft Store 版本使用 Microsoft 分配的 Store 身份并由 Microsoft 签名。
下方 GitHub Releases 提供签名侧载包和直接下载渠道。

<a href="https://apps.microsoft.com/detail/9PM0XKBFJC6R?hl=zh-cn&amp;gl=CN">
  <img src="https://get.microsoft.com/images/en-us%20dark.svg" width="200" alt="从 Microsoft Store 获取 Lumpeek" />
</a>

![Lumpeek 空格键预览示意图](website/public/hero.png)

Lumpeek 是独立开发的 Windows 文件预览工具。选中照片按空格，就能沿着胶片栏浏览同一文件夹的图片，放大检查对焦，在同一个窗口查看 EXIF 和 RGB 波形。Rust 核心负责识别格式和提取元数据，独立进程处理复杂文件，Windows 通过 GPU 合成图像。

本项目原名 QuickLook Next。仓库地址、包身份和安装包文件名保持不变，已有安装可以原地升级。

[访问沉浸式项目网站 →](https://sherlockchiang.github.io/QuickLook.Next/)

## 快速开始

1. 从[最新版本](https://github.com/SherlockChiang/QuickLook.Next/releases/latest)下载 `QuickLook.Next-Installer-*-win-x64.zip`。
2. 解压 ZIP，运行 `Install-ZH-CN.cmd`。
3. 同意管理员提示，完成安装，然后从开始菜单启动 **Lumpeek**。
4. 在文件资源管理器中选中文件，按 **空格键**。

安装程序包含已签名的 MSIX 和对应的项目开发证书。Windows 需要管理员确认，才能信任用于侧载的证书。该签名属于开发签名，不是商业 Authenticode 信任，因此 Windows 仍可能对安装脚本显示安全提示。

## 为什么选择 Lumpeek？

- **一键预览：** 按 `空格键` 打开或关闭预览，通过方向键跟随资源管理器选中项。在其他程序的“打开”和“保存”对话框里也能用。
- **完整图片体验：** 放大到原图像素并平移，旋转视图，并排对比两张图片，给透明图片换上棋盘格、白色或黑色背景，复制或另存整张图片或框选的部分，选取并复制图中的文字，查看 EXIF、色彩信息和波形，并通过底部胶片栏浏览相邻图片。
- **实用文档视图：** 阅读 PDF、Markdown、源代码、虚拟化 CSV 表格和近似 Office 版式。
- **结构化数据：** 以可切换工作表预览有明确边界的 SQLite 表数据，并提供浮动表头和真实的部分数据提示。
- **广泛格式支持：** 支持压缩包、音视频、字体、证书、可执行文件、电子书、邮件、文件夹等内容。
- **隔离解析：** 复杂解析器和光栅解码器运行在受限制、可取消的辅助进程中。
- **透明云端行为：** 仅在线文件会先显示下载状态；不支持的内容不会伪装成巨大的文件图标。
- **遵循 Windows 体验：** 支持高对比度、减少动态效果、键盘导航和多显示器 DPI。

## 快捷键

| 操作 | 快捷键 |
| --- | --- |
| 打开或关闭预览 | `空格键`。主动操作播放器后，空格键改为播放或暂停，`Esc` 关闭预览 |
| 关闭预览 | `Esc` |
| 用默认程序打开文件 | `Enter`，或点标题栏的打开按钮 |
| 复制文件路径 | `Ctrl+Shift+C` |
| 把文件移到回收站 | `Delete`，需要确认 |
| 更多命令：复制文件、用其他程序打开、在资源管理器中显示 | 标题栏的 `…` 按钮，或在预览上点右键 |
| 重新加载当前预览 | `F5` |
| 进入或退出全屏 | `F11` |
| 跟随资源管理器中的上一个或下一个项目 | 方向键 |
| 缩放图片 | 鼠标滚轮或 `+` / `-` |
| 重置图片视图 | `Home` 或 `Ctrl+0` |
| 浏览相邻图片 | 图片预览获得焦点时按 `Left` / `Right` |
| 旋转图片视图 | `R` / `Shift+R` |
| 切换透明图片的背景 | `B`、图片工具栏上的按钮或右键菜单：窗口颜色、棋盘格、白色、黑色。选择会被记住 |
| 并排对比两张图片 | `C`，或图片工具栏上的按钮。`Left` / `Right` 切换右边的图片，`Esc` 结束对比 |
| 对比时只移动其中一张 | 按住 `Ctrl` 拖动或滚动滚轮 |
| 复制图片 | `Ctrl+C`，或在图片上点右键 |
| 复制图片的一部分 | 按 `S` 后拖动，或直接按住 `Shift` 拖动。`Enter`、`Ctrl+C` 或双击选区复制，`Esc` 取消 |
| 把旋转或裁剪后的图片存成新文件 | `Ctrl+S`、选区旁的按钮或右键菜单。可存为 JPEG 或 PNG，不会改动原图 |
| 复制图片中的文字 | 按 `T`，拖动选择文字后按 `Ctrl+C`。已框选一部分时，`T` 直接复制其中的文字。识别由 Windows 在本机完成，支持的语言取决于系统已安装的语言 |
| 音视频快退或快进 | `Left` / `Right`（5 秒），`Shift+Left` / `Shift+Right`（30 秒） |
| 播放或暂停、静音 | `P` 或点击画面。操作播放器后也可按空格键。按 `M` 静音 |
| 调整播放速度 | `[` / `]` |
| 复制当前视频帧（最长边 4096 像素） | `Ctrl+C`，或在画面上点右键 |
| 视频逐帧前进或后退 | `,` / `.` |
| 视频全屏 | 双击画面或按 `F11`；`Esc` 返回窗口 |
| 切换 PDF 页面 | `Left` / `Up` / `Page Up` 和 `Right` / `Down` / `Page Down` |
| 跳转到 PDF、Word 或 PowerPoint 的指定页 | 点击页码或按 `Ctrl+G`，输入页码后按 `Enter` |
| 搜索 PDF 文字 | 按 `Ctrl+F` 搜索，按 `F3` / `Shift+F3` 切换到下一处 / 上一处。可在命中摘要中选择和复制文字 |
| 复制 PDF 文字 | 在文字上拖动选择，双击选词，三击选行，按 `Ctrl+C` 复制。`Shift` + 点击扩大选区，`Ctrl+A` 全选整份文档。扫描件没有可选的文字 |
| PDF 页面缩略图 | 文档多于一页时，按 `P` 或点页码旁的网格按钮，点击页面跳转 |
| PDF 目录 | 文档带目录时，按 `O` 或点页码旁的列表按钮，点击标题跳转 |
| 缩放 PDF | `Ctrl` + 鼠标滚轮、`Ctrl` + `+` / `-` 或双指捏合；`Ctrl+0` 恢复适应窗口 |
| 移动放大后的 PDF | 在文字以外的地方拖动、按住鼠标中键拖动、`Shift` + 方向键，或 `Shift` + 鼠标滚轮左右移动 |

通过 Tab 聚焦按钮后，空格键和 Enter 激活按钮。悬停查看视频缩略图不改变空格键的功能。每次切换文件后，空格键恢复为关闭预览。关闭预览只会隐藏窗口，Lumpeek 仍在系统托盘中等待使用。

视频播放时，将指针停在时间轴上可查看该位置的缩略图和时间，不会改变播放进度。无法提取画面时仍显示时间。

在资源管理器或桌面多选文件后按空格，使用计数两侧的箭头或 `Ctrl+PageUp` / `Ctrl+PageDown` 在选中项之间循环。按 `Ctrl+Enter` 或点击文件计数，以缩略图查看全部选中的文件，同时显示类型、大小和尺寸。PDF 显示首页，视频显示一帧画面。用方向键移动，按 `Enter` 打开文件，按 `Esc` 回到网格，滚动位置会保留。按住 `Ctrl` 滚动滚轮或拖动滑块可调整缩略图大小。按 `C` 或点击对比按钮后选两张图片即可并排对比，点击播放按钮则从选中的图片开始放映幻灯片。最多检查前 512 个选中项，超限或有不可预览的虚拟项时会标记“部分”。 也可以把单个文件或一组选中的文件拖进已打开的预览窗口。

图片完整显示时，按住图片直接拖出，就能把本地原文件复制到其他应用或文件夹。也可以拖动标题栏的文件类型标签、多选网格中的文件，或从胶片栏向上或向下拖出缩略图。图片放大后，拖动仍是平移；在胶片栏横向拖动仍是滚动。压缩包里的文件拖出的是副本。

**从压缩包取出文件** — 在列表、缩略图视图或打开的预览里按住文件，直接拖进聊天窗口或文件夹。选中文件后按 `Ctrl+C` 可复制，点提取按钮或按 `Ctrl+S` 可另存到指定位置。

**一次选中多个** — 在文件夹或压缩包里按住 `Ctrl` 或 `Shift` 单击，或按 `Ctrl+A` 全选，只选中、不打开。选好后可以一起拖出，按 `Ctrl+C` 一起复制；在压缩包里按 `Ctrl+S` 可一起提取到文件夹。压缩包里的文件夹会连同内容一起取出，已有的同名文件不会被覆盖，按 `Esc` 可中途取消。直接单击仍然是打开。提取支持受支持的本地压缩包中不超过 64 MiB 的未加密文件。从网上下载的压缩包，取出的文件会保留 Windows 的“来自互联网”标记。

从标题栏的 `…` 菜单或右键菜单打开 Windows 共享面板。可以共享当前项目，或共享完整选区内的所有本地项目。拖出文件时往上拖，预览窗口顶部会出现“拖到这里共享”，在那里松开即可共享这个文件。

**全屏幻灯片**　多选至少两张本地图片，预览其中一张时点击文件计数旁的播放按钮。幻灯片从当前图片开始循环，跳过其他文件和仅联机的图片。按空格暂停或继续，用左右方向键切图，按 Esc 或 F11 回到当前图片的窗口预览。移动鼠标可显示控制栏，点击秒数可在 3、5（默认）、10 秒之间切换。

**文件夹和压缩包**　点击顶部路径中的文件夹或压缩包，可跳回已浏览的上级位置。筛选框旁可切换列表和缩略图视图，两种视图都能按名称、修改时间、类型或大小排序。打开子目录或文件后，点标题栏的返回按钮或按 `Alt+←` 返回，保留筛选、排序、选中项和滚动位置。在输入框外也可以按 `Backspace`。预览图片时，左右键可按当前筛选和排序在同一目录的图片间循环。按 `Ctrl+PageUp` / `Ctrl+PageDown` 按当前顺序切换不同类型的文件，跳过子目录和加密条目。返回后按 `Alt+→` 或点前进按钮重新进入。缩略图视图支持图片、PDF 首页，以及文件夹中的视频画面。受支持的本地压缩包按需为不超过 8 MiB 的未加密图片和 PDF 生成缩略图，其他条目保留类型图标。

## 支持的内容

| 类别 | 预览体验 |
| --- | --- |
| 图片 | JPEG、PNG、APNG、GIF、WebP、BMP、TIFF；HEIC、AVIF 等格式可使用系统解码器；相机 RAW（CR2、CR3、NEF、ARW、DNG、RAF、ORF、RW2、PEF）显示文件内嵌的预览图 |
| PDF 和 Office | 可缩放、可选取文字、带目录导航、支持不同页面尺寸的 PDF，以及 DOCX、XLSX、PPTX 的近似预览 |
| 文本和数据 | 纯文本、源代码、配置文件、Markdown、CSV、TSV 和 SQLite 表格工作表 |
| 压缩包和软件包 | 有安全边界的文件列表、元数据摘要、软件包图标和受支持容器的内部文件预览 |
| 音视频 | Windows Media Foundation 支持的格式，包括摄像机的 AVCHD 录像（MTS、M2TS），并显示时长、帧率和编码；音频显示随播放滚动的声波，点击或拖动可跳转 |
| 专业格式 | 字体样张，EXE 和 DLL 的信息卡片，以及证书、ELF、Minidump、Torrent、邮件、电子书、CHM 和磁盘映像的元数据 |
| 文件夹 | 有安全数量限制的目录列表和按优先级加载的缩略图 |

部分格式依赖 Windows 可选解码器。Office 预览不会运行 Microsoft Office、宏、公式重算、嵌入脚本或浏览器引擎，因此复杂文档的版式可能与 Office 本身不同。
旧版二进制 Office 文件（`.doc`、`.xls`、`.ppt`）只显示文件信息。另存为 `.docx`、`.xlsx` 或 `.pptx` 后即可预览内容。

## 云端文件

Lumpeek 会区分已下载的云端文件和仅在线占位文件：

- 已下载的 OneDrive 等云端文件与本地文件使用相同的完整预览路径。
- 仅在线文件会先显示明确的下载状态。
- 下载完成后，Lumpeek 会重新探测真实内容并打开正确的预览。
- 下载可以取消并有超时限制，不会留下隐藏的后台读取。
- 无法安全确认可用性时，非图片格式会保留元数据视图，而不是回退成 Shell 文件图标。

## 校验下载

每个版本都在 Installer ZIP 旁提供 SHA-256 文件：

```powershell
$zip = Get-Item .\QuickLook.Next-Installer-*-win-x64.zip
Get-FileHash $zip.FullName -Algorithm SHA256
Get-Content "$($zip.FullName).sha256"
```

只有哈希一致，并且两个文件都来自本仓库 Releases 页面时才应继续安装。

## 系统要求

- Windows 10 1809 或更高版本，或 Windows 11。
- x64 处理器。
- 使用 Windows 文件资源管理器进行全局空格键集成。
- Windows 合成系统支持的显卡和驱动。

发布包已包含应用所需的 Windows App SDK 运行组件。部分图片和音视频格式仍可能需要 Windows 或 Microsoft Store 提供的可选解码器。

## 常见问题

### 按空格键没有反应

- 确认 Lumpeek 正在运行且系统托盘图标存在。
- 将 Windows 文件资源管理器切换到前台并选中文件。
- 结束文件重命名或资源管理器文本框输入；程序会有意在这些场景保留空格键。
- 在“打开”或“保存”对话框里，先点一下列表中的文件：输入文件名时空格仍是空格。搜索结果、主文件夹、库，以及旧式或程序自制的对话框无法确定文件在哪里，程序在这些地方不会有动作。
- 退出其他也在监听空格键的预览工具。

### 预览只显示元数据或部分结果

- 文件可能仍在从云端存储下载。
- Windows 可能没有该格式所需的可选解码器。
- 解析器可能达到了明确的大小、行数、页数或时间限制。
- SQLite 只采样有安全边界的行，并将不完整的工作表标记为“部分数据”。

### 反馈问题

请[创建 Issue](https://github.com/SherlockChiang/QuickLook.Next/issues)，说明 Windows 和 Lumpeek 版本、文件类型和大致大小、预期与实际结果、复现步骤及相关日志。请勿上传隐私文件。当前贡献状态和维护者工程流程参见 [`CONTRIBUTING.md`](CONTRIBUTING.md)。

<details>
<summary><strong>从源码构建</strong></summary>

需要 Windows x64 和 Desktop C++/MSVC 工具链、[`global.json`](global.json) 指定的 .NET SDK，以及 [`rust-toolchain.toml`](rust-toolchain.toml) 指定的 Rust MSVC 工具链。
先运行 `pwsh -NoProfile -File tools/doctor.ps1` 可只读检查这些依赖，不会自动下载或更改系统设置。

```powershell
.\build.ps1                       # 同步 VERSION 并执行 Release 构建
.\build.ps1 0.3.1                 # 设置并同步版本，然后构建
.\build.ps1 -Bump Patch -Test     # 递增补丁版本并运行全部测试
.\build.ps1 -Bump Patch -Package  # 递增版本，测试并生成本地安装包
.\build.ps1 -NoRestore            # 依赖已还原时快速重复构建
.\build.ps1 -Bump Patch -Install  # 测试、签名并更新当前用户的 MSIX
```

`VERSION` 是唯一权威版本源。构建入口会在编译前把它同步到原生 crate manifest 和
lock 文件，并输出 App 可执行文件路径。默认只生成本地二进制。显式使用 `-Install`
时会自动启用全部测试，要求 `.signing/` 中已有固定签名证书，关闭正在运行的 App，
然后更新当前用户的软件包；使用 `-Package` 会执行相同的测试、签名与打包，但不会
安装或关闭 App。`VERSION` 始终只写三段语义版本（例如 `0.3.1`）；输出的本地 MSIX
使用四段版本（例如 `0.3.1.1`）。同一语义版本的重复打包会自动递增 MSIX 的第四段
`X.Y.Z.N`，但不会修改 `VERSION`。第四段按渠道排序：本地构建使用 `1..32767`，
beta 使用 `32768..65534`，stable 使用 `65535`，因此同一基础版本的后续 beta 或
stable 可以直接升级本地构建；安装 beta 或 stable 后若要继续安装本地构建，请先
递增 Patch。正式签名与打包仍以 `tools/release.ps1` 为权威入口，发布产物生成到
`artifacts/`。

</details>

<details>
<summary><strong>架构与发布</strong></summary>

- `QuickLook.Next.App`：WinUI 3 外壳、预览 Presenter、输入处理和进程监管。
- `quicklook_next_native`：Rust 文件探测、资源管理器集成、解析器、缩略图和图片解码。
- `QuickLook.Next.ParserHost`：隔离处理压缩包、Office、电子书、可执行文件等结构化解析。
- `QuickLook.Next.RasterHost`：通过共享 GPU 表面隔离处理图片、PDF 和系统解码器渲染。
- App 与 Host 使用仅限当前用户、经过认证的命名管道，并通过取消和过期结果守卫确保请求隔离。

Pull Request 会运行 CI；贡献和验证要求参见 [`CONTRIBUTING.md`](CONTRIBUTING.md)。经过本地完整验证、标题以 `release:` 开头的提交会运行稳定版打包工作流。发布资产包含签名安装包、校验值、Release 元数据、更新元数据、构建清单和 SBOM。

工程边界和验证详情参见 [`docs/review-readiness.md`](docs/review-readiness.md)。

</details>

## 安全问题

请勿通过公开 Issue 披露尚未修复的安全漏洞。私密报告流程和敏感样本处理要求参见 [`SECURITY.md`](SECURITY.md)。

## 许可证

Lumpeek 的原创源代码和资产采用 [MIT License](LICENSE)。随附的第三方组件仍适用其各自的许可证和声明。
