<div align="center">

<br>

<picture>
  <source media="(prefers-color-scheme: dark)" srcset="assets/icons/logo-dark.png">
  <source media="(prefers-color-scheme: light)" srcset="assets/icons/logo-light.png">
  <img src="assets/icons/logo-light.png" width="112" height="112" alt="Halcyon">
</picture>

<h1 align="center">Halcyon</h1>

<h3>极轻常驻，断网自愈，一套内核覆盖校园网全场景。</h3>

<p>
  <strong>解压 2.7 MB · 常驻 3 MB 内存 · 关窗零渲染进程残留。</strong><br>
  以 Rust 编写的轻量级校园网自动登录与断网守护客户端，取意翠鸟（Halcyon）之灵动与「风平浪静、安稳畅通」。<br>
  内置 33+ 所高校预设与多协议自动探测，提供托盘轻量面板、无边框主窗口、Windows 系统服务与完整 CLI。
</p>

<p>
  <a href="https://github.com/likeisall/Halcyon/releases/latest"><img src="https://img.shields.io/github/v/release/likeisall/Halcyon?style=flat&label=release&labelColor=3f3f46&color=18181b" alt="Release"></a>
  <a href="https://github.com/likeisall/Halcyon/releases"><img src="https://img.shields.io/github/downloads/likeisall/Halcyon/total?style=flat&label=downloads&labelColor=3f3f46&color=18181b" alt="Downloads"></a>
  <a href="#兼容高校"><img src="https://img.shields.io/badge/schools-33%2B-0284c7?style=flat&labelColor=3f3f46" alt="33+ 高校预设"></a>
  <a href="LICENSE"><img src="https://img.shields.io/github/license/likeisall/Halcyon?style=flat&label=license&labelColor=3f3f46&color=18181b" alt="MIT License"></a>
  <br>
  <a href="#从源码构建"><img src="https://img.shields.io/badge/Rust-000000?style=flat&logo=rust&logoColor=white" alt="Rust"></a>
  <a href="#1-下载与启动"><img src="https://img.shields.io/badge/Windows-0078D6?style=flat&logo=data%3Aimage%2Fsvg%2Bxml%3Bbase64%2CPHN2ZyB4bWxucz0iaHR0cDovL3d3dy53My5vcmcvMjAwMC9zdmciIHZpZXdCb3g9IjAgMCAxNCAxNCIgZmlsbD0iI2ZmZiI%2BPHBhdGggZD0iTTAgMGg2LjV2Ni41SDB6bTcuNSAwSDE0djYuNUg3LjV6TTAgNy41aDYuNVYxNEgwem03LjUgMEgxNFYxNEg3LjV6Ii8%2BPC9zdmc%2B" alt="Windows"></a>
  <a href="#linux-与路由器无头版"><img src="https://img.shields.io/badge/Linux-FCC624?style=flat&logo=linux&logoColor=black" alt="Linux"></a>
  <a href="#命令行-cli"><img src="https://img.shields.io/badge/CLI-18181b?style=flat&logo=gnubash&logoColor=white" alt="CLI"></a>
</p>

<p>
  <a href="https://github.com/likeisall/Halcyon/releases/latest">下载最新版</a> ·
  <a href="#核心特性">核心特性</a> ·
  <a href="#使用教程">使用教程</a> ·
  <a href="#兼容高校">兼容高校</a> ·
  <a href="#命令行-cli">命令行</a> ·
  <a href="#从源码构建">源码构建</a>
</p>

</div>

> [!NOTE]
> **免责声明**：本项目仅用于个人校园网日常认证登录与断网重连，请遵守所在高校网络管理规定。

## 核心特性

- **极轻常驻**：守护进程与 WebView2 界面彻底分离，解压约 `2.7 MB`、常驻内存约 `3 MB`，关窗即完全退出渲染进程，闲置 CPU 接近零占用。
- **断网自愈**：监听网卡变动与系统休眠唤醒事件自动重连，辅以可配置兜底检测间隔；多账号按优先级自动故障转移。
- **双模式运行**：默认随当前用户登录自启（零管理员权限）；可选安装 Windows 系统服务（`HalcyonService`），开机进入桌面即联网。
- **33+ 所高校兼容**：内置 34 条预设（33 所高校 + 1 项通用预设），覆盖 `eportal`、`eportal_legacy`、`acsetting`、`drcom` 四种协议；支持自动探测门户、识别深澜 Srun / 锐捷等未内置系统并一键导出脱敏诊断包。
- **安全与隐私**：密码通过 Windows DPAPI 本地加密，接口与命令行永不回显明文；校园网认证与自助查询显式直连不走系统代理；诊断包自动抹除学号、密码、姓名与 IP。
- **跨平台核心**：核心库 `halcyon-core` 零 Windows 依赖，可在 Linux 或路由器直接编译为无头守护与 CLI。

---

## 使用教程

### 1. 下载与启动

前往 [Releases](https://github.com/likeisall/Halcyon/releases/latest) 按需选择任意版本（Windows 11 默认内置 WebView2 Runtime）：

| 发行形态 | 文件名 | 说明 |
| :--- | :--- | :--- |
| **安装版（推荐）** | `Halcyon-<version>-win-x64-setup.exe` | 安装至 `%LocalAppData%\Programs\Halcyon`（无需管理员权限），自动创建快捷方式并支持系统「设置 → 应用」卸载；后续运行新版安装包即可覆盖升级并保留配置与账号。 |
| **便携免安装版** | `Halcyon-<version>-win-x64-portable.zip` | 解压到**普通权限的固定目录**（如 `D:\Apps\Halcyon\`，勿放临时或低权限沙箱目录），保持 `Halcyon.exe`、`Halcyon.com`、`WebView2Loader.dll` 同目录，双击 `Halcyon.exe` 运行。 |
| **Linux 无头版** | `halcyon-<version>-linux-x64.tar.gz` | 解压后直接通过 `./halcyon daemon --headless` 与 CLI 使用。 |

> [!TIP]
> **SmartScreen 放行**：个人开源发行包未购买商业签名证书，首次运行如遇系统拦截，可先核对 Release 附带的 `SHA256SUMS.txt`：
>
> ```powershell
> Get-FileHash .\Halcyon-3.0.0-win-x64-setup.exe -Algorithm SHA256
> Get-Content .\SHA256SUMS.txt
> ```
>
> 确认哈希一致后，点击弹窗中的 **更多信息 → 仍要运行**。

### 2. 配置校园网门户

点击左下角 **设置**，切换到顶部的 **网络与门户**：

- **方式一（推荐）**：在「高校预设」搜索并选择你的学校；如果预设未固化门户 IP，直接在下方「自动探测门户」点击 **开始探测**，探测成功后点 **应用到设置**。
- **方式二（手动）**：填写门户地址、端口与认证协议；如校园网提供余额/设备查询页，填好「自助服务网址」。
- 修改完成后点击 **保存设置** 使其生效。

### 3. 添加与排序账号

1. 点击左侧栏 **账号** → 右上角 **＋ 新增账号**，填写备注、学号、运营商与密码并保存。
2. 第 1 项为主账号，其余为备选账号（主账号登录失败或欠费时自动顺延尝试）。
3. 悬停账号行左侧可拖拽排序，也可通过 `↑` `↓` 调整优先级，点击 **使用** 可立即切换当前账号。

### 4. 日常使用

- **状态**：查看联网状态、当前账号、本机 IP、实时流量与认证门户；点击「当前账号」可快速切号，点击「实时流量」可展开 48 秒实时速率折线图。
- **自助服务**：点击左侧栏 **自助服务**，按需查询账户余额、套餐流量与在线设备，支持验证码提交与强制下线其他设备（仅切入或手动刷新时查询，后台不做静默轮询）。
- **日志**：按全部 / 警告 / 错误或关键词筛选运行记录，支持一键复制与导出。
- **托盘轻量面板**：左键点击右下角翠鸟托盘图标弹出轻量悬浮窗，一眼查看状态、快切账号或一键上下线；右键提供精简菜单。

### 5. 个性化、开机自启与系统服务

进入 **设置 / 常规**（所有开关即时生效）：

- **界面偏好**：支持浅色 / 深色 / 跟随系统、6 种强调色、4 档文字大小，以及状态变化桌面通知（可点 **测试…** 验证）。
- **开机自动启动（推荐）**：随当前用户登录静默启动到托盘，无需管理员权限，适合大多数用户与多人共用电脑。
- **Windows 系统服务（可选）**：仅建议**个人独享电脑**开启。点击 **安装服务** 并通过一次 UAC 授权后，开机未登录 Windows 前即可联网；桌面登录后托盘会自动退为轻量前端与服务通信，不会双开抢登。随时可点 **卸载服务** 无损退回用户模式（保留原配置与账号）。

### 6. 从旧版 CampusNet 迁移

1. 进入 **设置 / 迁移与诊断**，在「导入旧版配置」点击 **选择…** 选中旧版程序目录（兼容 WinUI 3 v2.x 与 Go v1），再点 **导入**。
2. 覆盖前会自动在当前目录生成备份；同一 Windows 用户的加密密码会自动无损迁移，无需重输。
3. 确认新版运行正常后，关闭旧版的开机自启即可。

---

## 兼容高校

内置 **33 项高校预设** + 1 项通用预设，覆盖 `eportal`、`eportal_legacy`、`acsetting`、`drcom` 四种协议。未在表中的 Dr.COM / 华为 ePortal 高校可直接选用「通用 Dr.COM 新版 ePortal」并点击 **开始探测** 自动适配；若为深澜 Srun / 锐捷 ePortal 等暂未内置系统，程序会自动识别并引导导出脱敏诊断包，欢迎前往 [提交高校适配请求](https://github.com/likeisall/Halcyon/issues/new?template=school_request.yml)。

<details>
<summary><strong>展开查看全部 33 项内置高校预设明细</strong></summary>

<br>

| 高校 | 校区 / 范围 | 协议 | 备注 |
| :--- | :--- | :--- | :--- |
| 天津科技大学 | 通用 | `eportal` | 需自动探测或手填门户地址 |
| 重庆交通大学 | — | `eportal` | 需自动探测或手填门户地址 |
| 中国海洋大学 | — | `eportal` | 需自动探测或手填门户地址 |
| 延安大学 | — | `eportal` | 需自动探测或手填门户地址 |
| 北京工业大学 | 宿舍区 | `eportal` | 账号常带 `@campus` 后缀 |
| 江西理工大学 | 南昌校区 | `eportal` | 需自动探测或手填门户地址 |
| 赣州职业技术学院 | 教学楼 | `eportal` | — |
| 南京理工大学紫金学院 | — | `eportal` | 需自动探测或手填门户地址 |
| 北京信息科技大学 | — | `eportal` | 需自动探测或手填门户地址 |
| 江西职业技术大学 | — | `eportal` | — |
| 安徽理工大学 | 合肥校区 | `eportal` | — |
| 安徽理工大学 | 淮南校区 | `drcom` | Wi-Fi 用 GET，有线可切 POST |
| 南京邮电大学 | — | `eportal` | HTTPS:802 自签名，前缀 `,0,`，电信 `@njxy` |
| 中南大学 | — | `eportal` | HTTPS:802 自签名 |
| 东南大学 | SEU-WLAN | `eportal` | 一卡通号，前缀 `,0,`（SEU-ISP 多为 804 端口） |
| 南京工业大学 | — | `eportal` | 前缀 `,0,` |
| 广东财经大学 | 佛山校区 | `eportal` | 前缀 `,0,` |
| 合肥师范学院 | — | `eportal` | 华为 ePortal，前缀 `,0,` |
| 绍兴大学 | — | `eportal` | 前缀 `,0,`，未登录时探测自动捕获 AC IP |
| 深圳大学 | 宿舍区 | `eportal` | 前缀 `,1,`（教学区深澜 Srun 暂未内置） |
| 南通科技职业学院 | — | `eportal_legacy` | `c=Portal` + 前缀 `,0,` |
| 中国矿业大学 | — | `eportal_legacy` | `c=Portal` |
| 莆田学院 | — | `eportal_legacy` | 需自动探测或手填门户地址 |
| 安徽大学 | — | `eportal_legacy` | `c=Portal` |
| 广州理工学院 | — | `acsetting` | POST，未登录时探测自动捕获 AC/MAC |
| 桂林旅游学院 | — | `acsetting` | POST，需自动探测或手填门户地址 |
| 聊城大学 | — | `acsetting` | GET + 十六进制 `ipm`，电信 `@dx` / 联通 `@lt` |
| 重庆师范大学 | — | `acsetting` | POST，前缀 `,0,` |
| 长沙理工大学 | — | `acsetting` | POST，前缀 `,0,` |
| 苏州大学 | — | `acsetting` | POST，需自动探测或手填门户地址 |
| 长春理工大学 | — | `drcom` | POST，需自动探测或手填门户地址 |
| 北京科技大学 | — | `drcom` | GET，需自动探测或手填门户地址 |
| 九江科技职业大学 | — | `drcom` | GET，需自动探测或手填门户地址 |

</details>

---

## 命令行 CLI

在终端中可直接运行 `.\Halcyon <子命令>`（自动经同目录 `Halcyon.com` 同步输出与返回退出码）：

```text
常用命令：
  status                              查看联网与守护状态
  login [--force] [--once] [--wait]   触发登录（无守护时执行单次登录）
  logout                              下线并暂停自动守护
  switch <序号|学号|名称> [--wait]    切换账号
  discover [--hint H] [--apply]       自动探测门户与自助服务
  selfservice [序号|学号] [--captcha] 查询余额、套餐与在线设备
  kick <session_id> [--uid U]         下线指定在线设备
  accounts [list|add|remove|move]     管理账号列表（永不回显密码）
  presets [关键词]                    搜索内置高校预设
  migrate <旧版目录>                  从旧版目录安全导入（先备份）
  diag [--export [文件]]              网络诊断 / 导出脱敏诊断包
  install / uninstall                 开启 / 关闭当前用户开机自启
  service <status|install|uninstall>  管理 Windows 系统服务
  update                              手动检查 GitHub Releases 更新
  daemon [--headless] [--open-ui]     启动后台守护
  ui / panel                          独立打开主窗口 / 托盘轻量面板

通用选项：--json  |  --data-dir <目录>  |  --allow-multi
退出码：0 成功/在线 · 1 一般错误 · 2 参数错误 · 3 离线/未发现 · 4 已暂停/权限不足
```

---

## 从源码构建

### Windows（x64）

需安装 Rust（`x86_64-pc-windows-gnu`）与 MinGW64 `gcc` / `windres`：

```powershell
powershell -NoProfile -ExecutionPolicy Bypass -File .\build.ps1
```

构建产物输出至 `dist/`（含 `Halcyon\`、`Halcyon-<version>-win-x64-setup.exe`（需 Inno Setup 6）、`Halcyon-<version>-win-x64-portable.zip` 与 `SHA256SUMS.txt`）。

### Linux 与路由器无头版

```bash
cargo build --release --bin halcyon
./target/release/halcyon daemon --headless --data-dir ~/.config/halcyon
```

---

## 开源协议与致谢

- 本项目基于 [MIT License](LICENSE) 开源。
- 界面排布与交互设计的极简风格深受 **Magpie** 启发，在此致谢。
