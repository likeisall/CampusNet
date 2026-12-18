# Halcyon

轻量级校园网自动登录与断网守护客户端（原 CampusNet v3），使用 **Rust** 重写（零外部异步运行时、守护与窗口彻底拆进程）。取意翠鸟（Halcyon）之灵动与「风平浪静、安稳畅通」——采用 Magpie 风格黑白灰分层界面，仅以语义状态点表达连接状态，同时提供系统托盘 Mini 悬浮窗、完整主窗口、Windows 系统服务双模式与完整 CLI。

> **免责声明**：本项目仅用于自动化日常个人校园网认证登录与断网重连，请遵守所在高校网络管理规定；仓库内不包含任何个人学号、密码或私有门户地址。

---

## 核心特性

- **极低体积与常驻占用**：同步多线程 + `std::net::TcpListener`（无 `tokio` / `hyper` / `axum`）；守护进程永不加载 WebView2，开窗时拉起独立 `panel` / `ui` 子进程，关闭即完全退出（0 残留）。
- **零闲置轮询**：依托 Windows `NotifyUnicastIpAddressChange`（网卡/IP 变更）与 `WM_POWERBROADCAST`（休眠唤醒）事件触发，仅保留可配置兜底间隔（默认 `60s`）；托盘通过事件推送与 `RegNotifyChangeKeyValue` 更新；实时流量仅在开窗且可见时按需采样（64 位 `GetIfTable2`，防 4 GB 溢出，自动过滤 FlClash/WSL/Hyper-V/VPN 等虚拟网卡）。
- **双模式常驻**：
  - **默认用户模式**：随当前用户登录自启，零管理员权限，原地无损兼容解密旧版 CampusNet WinUI 3 v2.x 写入的 `dpapi:` 密文（双熵无缝兼容），升级无需重输密码。
  - **可选 Windows 系统服务（`HalcyonService`）**：支持登录 Windows 前即可联网；通过 UAC 提权 + **一次性 DACL 受限本机命名管道** 传输凭据（明文不落盘、不进命令行），并使用 `DPAPI LOCAL_MACHINE`（独立熵 `Halcyon-Service-DPAPI-v1`）加密写入 `service-accounts.txt`。桌面端检测到服务 IPC 存活时自动切换为轻量托盘前端（经 SSE 接收并弹出用户会话桌面通知），绝不双实例抢登。
- **Magpie 风格界面与 Mini 悬浮窗**：
  - 支持浅色 / 深色 / 跟随系统，Windows 11 原生标题栏通过 DWM 同步染画布色；
  - 托盘左键贴边弹出无标题栏、圆角、`WS_EX_TOOLWINDOW` 置顶 Mini 悬浮窗（`328 px` 宽、高度自适应），支持一键登录/下线、展开快速切号、查看双行 IP/速率与余额、打开主窗口与退出；失焦 / 再点托盘 / 按 `Esc` 即退出子进程（`240 ms` 防抖）；右键保留精简兜底菜单；
  - 主窗口包含 **状态 / 账号 / 设置 / 日志** 4 个分段页签，状态页流量行点击可原地展开 48 点极细黑白 SVG 折线，支持自助服务余额/套餐/在线设备下线与内联验证码，导入旧版配置支持原生 Windows 资源管理器选择文件夹。
- **33+ 所高校兼容与异厂商识别**：内置 34 条预设（1 条通用 + 33 所 Dr.COM / 华为高校），覆盖 `eportal`、`eportal_legacy`（`c=Portal`）、`acsetting`（GET/POST + 十六进制 `ipm`）与经典 `drcom` 4 种协议，支持 `,0,`/`,1,` 前缀、HTTPS 自签名（`:802` `insecure_tls`）、302 捕获与自定义运营商后缀；遇到 **深澜 Srun / 锐捷 ePortal** 会自动识别并引导导出脱敏诊断包。
- **跨平台无头核心**：`crates/halcyon-core` 零 Windows 依赖；Linux / 路由器环境下可直接编译为无头守护与 CLI（非 Windows 默认通过 `rustls` 提供 TLS）。
- **手动检查更新**：仅在用户主动点击或运行 `Halcyon update` 时查询 GitHub Releases 最新版本并跳转到浏览器下载，绝不静默下载或覆盖程序。

---

## 实测体积与占用对比

| 样本 | 解压体积（文件数） | zip 体积 | 闲置私有提交 (`PrivateUsage`) | 闲置工作集 (`WorkingSet`) | 闲置 CPU 增量 |
| :--- | :---: | :---: | :---: | :---: | :---: |
| 旧版 WinUI 3 v2.2.2（非自包含） | `38.74 MB`（49 文件）* | `10.53 MB` | — | — | — |
| 旧版 Go v1.1.2 | `11.48 MB` | `4.68 MB` | — | — | — |
| **Halcyon v3.0.0（无头守护）** | **`~2.86 MB`（3 文件）** | **`~1.26 MB`** | **`2.55 MB`** | **`7.47 MB`** | **`0.0 ms`** |
| **Halcyon v3.0.0（`-background` 托盘）** | **`~2.86 MB`（3 文件）** | **`~1.26 MB`** | **`2.99 MB`** | **`10.21 MB`** | **`0.0 ms`** |

> *旧版 WinUI 3 v2.2.2 另需安装 .NET 9 Desktop Runtime 与 Windows App SDK 1.6；Halcyon v3.0.0 仅需系统自带的 Microsoft Edge WebView2 Runtime（Windows 11 默认内置），3 个文件为 `Halcyon.exe`、`Halcyon.com` 与 `WebView2Loader.dll`。
> Mini 悬浮窗冷弹至首帧就绪实测约 `474–537 ms`，关闭后 `Halcyon.exe` 与 `msedgewebview2.exe` 进程数全部精确回落至基线（0 残留）。

---

## 快速开始

### 1. 环境要求
- Windows 10/11（x64），已安装 Microsoft Edge WebView2 Runtime（仅打开界面时需要；纯无头 CLI/守护不依赖）。

### 2. 部署与启动
1. 下载发行包 `Halcyon-<version>-win-x64.zip` 并解压到**普通权限的固定目录**（例如 `D:\Apps\Halcyon\`）。
   - **请勿**放到带 `Low Mandatory Level`（低完整性级别）的沙箱/临时目录，否则系统托盘图标创建、开机自启注册表写入与 UAC 服务安装可能被 Windows 拦截。
2. 保持 `Halcyon.exe`、`Halcyon.com`、`WebView2Loader.dll` 三个文件位于同一目录。
3. 双击 `Halcyon.exe` 启动后台守护并打开主窗口：
   - 在 **设置** 页搜索选择所在高校预设（部分高校如天津科技大学预设留空门户 IP，请点击 **开始探测** 或手动填写门户地址），点击 **保存设置**；
   - 在 **账号** 页添加主账号（可按优先级添加多个备选账号，支持拖拽或箭头排序）；
   - 按需开启 **随当前用户开机自启** 或切换为 **Windows 系统服务**。

### 3. 校验与 Windows SmartScreen 放行
开源个人发布包暂未购买商业 EV 代码签名证书，首次运行可能弹出 Windows SmartScreen 提示「Windows 已保护你的电脑」：
1. 先核对官方 Release 附带的 `SHA256SUMS.txt`：
   ```powershell
   Get-FileHash .\Halcyon-3.0.0-win-x64.zip -Algorithm SHA256
   Get-Content .\SHA256SUMS.txt
   ```
2. 确认哈希完全一致后，在 SmartScreen 弹窗中点击 **更多信息** → **仍要运行**；也可右键文件 → **属性** → 勾选 **解除锁定** 后确定。

---

## 双模式常驻与安全说明

| 维度 | 默认：用户会话模式 | 可选：Windows 系统服务模式 |
| :--- | :--- | :--- |
| 管理员权限 | 无需 | 仅安装 / 卸载时弹出一次 UAC |
| 联网时机 | 当前用户登录后 | 开机进入登录界面前即可联网 |
| 凭据文件与加密 | `accounts.txt`（`dpapi:`，当前用户） | `service-accounts.txt`（`dpapi-lm:`，`LOCAL_MACHINE`，仅 `SYSTEM`/`Administrators` ACL） |
| 托盘与界面 | 同进程托管托盘，按需拉起 `panel`/`ui` | 桌面登录后自动退为轻量托盘前端，通过 SSE 连接服务 IPC 与转发桌面通知，不重复联网 |
| 适用场景 | 通用（推荐多人共享电脑使用） | **仅推荐个人单用户电脑** |

- **卸载服务**：在设置页点击 **卸载服务** 或执行 `Halcyon service uninstall`，会停止并移除 `HalcyonService` 并删除 `service-accounts.txt` 与 `service-owner.sid`，**原 `accounts.txt` 与 `config.json` 完整保留**，无损退回用户模式。
- **本机 IPC 与隐私边界**：
  - 守护进程监听 `127.0.0.1` 随机端口，使用 32 字节随机 Token 写入 `.ipc.json`（受 NTFS ACL 限制）；WebView2 首次加载后立即通过 `history.replaceState` 清除 URL 中的 `?token=`，后续全部请求走 `Authorization: Bearer` 头。
  - 所有 HTTP API 与 CLI **永不返回明文密码**；编辑账号时密码留空即保留原密文。
  - 所有探活、登录与自助服务请求均**显式禁用系统代理**，避免被本机代理工具拦截；仅手动检查更新时允许复用系统代理访问 GitHub。
  - **导出脱敏诊断** 会自动抹除密码、DPAPI 密文、学号、姓名与门户/本机 IP。

---

## 从旧版（CampusNet WinUI 3 v2.x / Go v1）迁移

- **方式 A（界面导入）**：在 **设置 → 从旧版目录导入配置** 中点击 **浏览…**（或点自动发现的旧目录标签），再点 **导入**。覆盖前会自动在当前目录创建 `backup-before-migrate-<时间戳>` 备份目录；同一 Windows 用户的 `dpapi:` 密文会自动原地解密（系统服务模式下也会在用户态内存解密后安全重加密写入 `service-accounts.txt`），无需重输密码。
- **方式 B（命令行导入）**：
  ```powershell
  .\Halcyon migrate "D:\Apps\CampusNet-WinUI"
  ```
- **切换开机自启**：确认新版运行正常后，先在旧版关闭开机自启（或清理旧注册表 `HKCU\Software\Microsoft\Windows\CurrentVersion\Run\CampusNet`），再在新版开启开机自启或安装系统服务。

---

## 命令行手册（CLI）

在 Windows 终端中可直接输入 `.\Halcyon <命令>`（Windows 按 `PATHEXT` 优先执行同级 `Halcyon.com` 控制台垫片，支持同步输出、管道与退出码，而双击 `Halcyon.exe` 无黑框闪烁）。

```text
常用子命令：
  status                              查看当前守护与联网状态
  login [--force] [--once] [--wait]   触发登录（无守护时执行单次登录）
  logout                              下线并暂停自动守护
  switch <序号|学号|名称> [--wait]    手动切换账号
  discover [--hint H] [--apply]       自动探测校园网门户与自助服务
  diag [--export [文件]]              运行网络诊断或导出脱敏诊断包
  selfservice [序号|学号] [--captcha] 查询余额、套餐与在线设备
  kick <session_id> [--uid U]         强制下线指定在线设备
  presets [关键词]                    查看/搜索内置 33+ 所高校预设
  accounts [list|add|remove|move]     管理账号列表（永不回显密码）
  migrate <旧版目录>                  从旧版目录安全导入（先备份）
  service <status|install|uninstall>  管理 Windows 系统服务
  install / uninstall                 开启 / 关闭当前用户开机自启
  update                              手动检查 GitHub Releases 最新版本
  daemon [--headless] [--open-ui]     启动后台守护进程
  ui / panel                          独立打开主窗口 / Mini 悬浮窗
  version / help                      显示版本 / 帮助

兼容旧版短参数：
  -background  -diag  -discover  -once  -force  -install  -uninstall  -version  -allow-multi  -h

通用选项：
  --json                              以 JSON 输出结果
  --data-dir <目录>                   指定配置与数据目录（默认程序所在目录，亦可设环境变量 HALCYON_DATA_DIR）
  --allow-multi                       允许运行多个实例
```

**退出码约定**：`0` 成功/在线 · `1` 一般错误 · `2` 参数错误 · `3` 离线/未运行/未发现 · `4` 已暂停/不支持厂商/权限不足。

**常用示例**：
```powershell
.\Halcyon version --json
.\Halcyon status --json
.\Halcyon presets 南京
.\Halcyon discover --apply
.\Halcyon accounts add 20990001 "your-password" 中国联通 主账号
.\Halcyon diag --export .\diag.json
```

---

## 从源码构建

### Windows（`x86_64-pc-windows-gnu` + MinGW64 GCC）
需要 Rust 工具链（`x86_64-pc-windows-gnu`）、MinGW64 `gcc` 与 `windres`：

```powershell
powershell -NoProfile -ExecutionPolicy Bypass -File .\build.ps1
```

产物输出至 `dist/`：
- `dist\Halcyon\`（`Halcyon.exe`、`Halcyon.com`、`WebView2Loader.dll`）
- `dist\Halcyon-3.0.0-win-x64.zip`（UTF-8 编码）
- `dist\SHA256SUMS.txt`

支持便携工具链参数：`-RustupHome`、`-CargoHome`、`-TempDir`、`-Gcc`、`-WebView2LoaderDll`、`-SkipClippy`、`-SkipTests`、`-SkipMusl`。

### Linux / 路由器无头版
在 Linux 环境（需 `cc` 用于编译 `ring`）：
```bash
cargo build --release --bin halcyon
./target/release/halcyon daemon --headless --data-dir ~/.config/halcyon
```

在无 `musl` C 交叉编译器的 Windows 宿主机上，可单独验证跨平台核心 `halcyon-core` 零 Windows 依赖：
```powershell
cargo check -p halcyon-core --target x86_64-unknown-linux-musl
```

---

## 工程目录结构

```text
Halcyon/
├── Cargo.toml                 # workspace + release 体积优化 (opt-level="z", fat LTO, strip, panic="abort")
├── build.ps1                  # Windows 一键检查、编译、打包与 SHA256 生成脚本
├── assets/
│   ├── icons/                 # 翠鸟品牌图标：app.ico + 8 枚托盘 .ico + 4 枚通知 .png
│   └── presets/schools.json   # 34 条高校预设（1 通用 + 33 高校）
├── shim/halcyon_com.c         # ~16.5 KB Windows CUI 垫片
├── web/                       # Magpie 风格零框架前端（include_str! 内嵌）
├── tools/
│   ├── genicon.py             # 翠鸟矢量图标生成器（Python + Pillow）
│   └── bench.py               # Windows 内存 / CPU 采样脚本
└── crates/
    ├── halcyon-core/          # 纯跨平台无头核心（零 Windows 依赖）
    └── halcyon/               # 可执行入口（Windows 托盘/WebView2/DPAPI/服务；非 Windows 纯无头）
```

## 开源协议

基于 [MIT License](LICENSE) 发布。
