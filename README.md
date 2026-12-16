# CampusNet（WinUI 3 版）

基于 **.NET 9 + WinUI 3** 构建的 Dr.COM ePortal 校园网自动登录与守护客户端，提供系统托盘驻留、多账号主备切换、Windows DPAPI 本地加密、自助服务整合与通用门户自动探测。

## 主要特性

- **断网自动重连与秒登**：定时巡检 + 监听网卡/IP 变更与系统休眠唤醒事件，联网即刻认证；支持指数退避冷却与门户失联止损。
- **多账号主备切换**：按优先级顺序自动切换备选账号，并支持在状态页、账号页或托盘菜单一键手动切换。
- **Windows DPAPI 加密存储**：`accounts.txt` 中的密码通过当前 Windows 用户 `CryptProtectData`（`dpapi:` 前缀）加密落盘，旧版明文文件首次读取自动无感迁移，账号管理界面不回显旧密码。
- **自助服务整合**：支持查看账户余额、套餐状态、在线设备列表并一键将指定设备踢下线（内置图形验证码内联面板与刷新）。
- **通用门户自动探测**：
  - 设置页内置「自动探测门户」按钮；
  - 命令行支持 `CampusNet.exe -discover`；
  - 随发布附带零依赖脚本 `discover-portal.ps1`（支持 `-Apply` 自动写入 `config.json`）。
- **实时流量与外观定制**：实时网速折线图、累计流量统计，支持浅色/深色主题、多套固定底色、云母透明（需 **Windows 11**，Windows 10 自动回退为纯净浅灰）与多套主色调切换。

## 运行环境要求

运行默认非自包含（Framework-Dependent）发布产物时，终端设备需满足以下条件：

- **操作系统**：Windows 10 2004（Build 19041）及以上 / Windows 11（x64）
- **运行时 1**：`.NET 9 Windows Desktop Runtime (x64)`
- **运行时 2**：`Windows App Runtime 1.6`（`>= 1.6.250205002`）

> 若希望免安装运行时，可在构建时附加 `-SelfContained` 生成自包含发布目录（体积会相应增大）。

## 数据目录与安全说明

- **便携同目录落盘**：`config.json`、`accounts.txt`、`campusnet.log` 均保存在 `CampusNet.exe` 同级目录下。请将程序解压并放置在**当前用户可写的目录**（例如用户目录或数据盘独立文件夹），**切勿**直接放入 `C:\Program Files` 等受保护目录。
- **切勿打包分享数据目录**：分享程序时请只分发干净的发布包，**不要**将包含 `accounts.txt`、`config.json` 或 `campusnet.log` 的整个目录压缩外发。
- **DPAPI 绑定范围**：密码加密绑定到**当前 Windows 用户账户与当前设备**，无法在其他电脑或重装系统后直接解密；若保存账号表时存在无法解密的历史密文，留空会保留原密文并给出提示。
- **协议明文传输限制**：Dr.COM ePortal 兼容模式（`login_method=1, en_md5=0`）通过 **HTTP GET** 提交登录凭据（校园网认证协议本身限制），请仅在受信任的校园网内网环境使用。

## 账号文件格式（`accounts.txt`）

每行一个账号（`#` 开头为注释，第 1 行为主账号，其余按顺序作为备选）：

```text
学号|运营商|密码|名字(可选)
```

- **运营商**：支持 `校园网`（`campus`）、`中国联通`（`联通`/`unicom`）、`中国移动`（`移动`/`cmcc`）、`中国电信`（`电信`/`telecom`）。
- **字符限制**：密码与各字段均**不能包含 `|`（竖线）或换行符**。
- **加密迁移**：手工写入明文密码后，程序下次读取时会自动将其加密为 `dpapi:` 密文并写回文件。

## 快速构建

> 构建依赖：`.NET 9 SDK`（Windows x64）。

```powershell
# 运行全部单元测试并发布 WinUI 3 Unpackaged (win-x64)
powershell -NoProfile -ExecutionPolicy Bypass -File .\build.ps1
```

常用构建参数：

- `-Configuration Release|Debug`：指定构建配置（默认 `Release`）
- `-SkipTests`：跳过 `CampusNet.Core` 单元测试
- `-SelfContained`：构建包含 .NET 与 Windows App SDK 运行时的自包含包
- `-DotnetExe <path>`：显式指定 `dotnet.exe` 路径（未指定时回退环境变量 `CAMPUSNET_DOTNET`，再回退 `PATH`；显式指定但路径不存在时直接报错）
- `-OutDir <dir>`：自定义发布输出目录（默认 `dist\CampusNet-WinUI`；若目标目录已含 `accounts.txt` 或 `config.json`，为防误删将自动中止，除非传入 `-Force`）
- `-Force`：允许覆盖已包含 `accounts.txt` 或 `config.json` 的输出目录

## 命令行用法

```text
CampusNet.exe [-background | -diag | -discover | -once | -force | -install | -uninstall | -version | -allow-multi | -h | -help]
```

- `-background`：启动后直接隐藏到系统托盘（开机自启默认参数；若托盘初始化失败将自动显示主窗口）
- `-diag`：只读诊断外网连通性、门户可达性与 `loadConfig` 协议参数
- `-discover`：只读探测当前网络的 Dr.COM 登录门户与自助服务地址
- `-once`：执行单次检测并在需要时登录
- `-force`：执行单次强制登录（跳过探测与冷却）
- `-install`：启用当前用户开机静默自启
- `-uninstall`：关闭当前用户开机静默自启
- `-version`：输出当前版本号并退出
- `-allow-multi`：跳过单实例互斥锁检查，允许同时启动多个实例
- `-h` / `-help`：显示命令行用法并退出

> **开机自启写入位置**：优先写入当前用户注册表 `HKCU\Software\Microsoft\Windows\CurrentVersion\Run`（值名 `CampusNet`）；若注册表写入受限，自动回退到当前用户启动目录 `Startup\CampusNet-AutoLogin.cmd`。

## 许可证

本项目基于 [MIT License](LICENSE) 开源。
