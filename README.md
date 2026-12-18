<div align="center">

<img src="docs/brand/icon-f.svg" alt="PhoneBridge Logo" width="88" height="88" />

# PhoneBridge

**纯本地 · 零云端 · 1 对 1 私密协同 —— 连接你的 Android 与 Windows 11**

[![Release](https://img.shields.io/badge/Release-v2.3.4-1f6feb?style=flat-square)](https://github.com/Reedemer431/PhoneBridge/releases/latest)
[![Platform](https://img.shields.io/badge/Platform-Windows%2011%20x64%20%7C%20Android%2010%2B-2ea043?style=flat-square)](#快速下载与上手)
[![Core](https://img.shields.io/badge/Core-Rust%20%2B%20WPF%20%2B%20Compose-dea584?style=flat-square)](#分层架构与智能选路)
[![Security](https://img.shields.io/badge/Security-mTLS%201%3A1%20%C2%B7%20Zero%20Cloud-8957e5?style=flat-square)](#隐私与安全设计)
[![License](https://img.shields.io/badge/License-GPL--3.0-blue?style=flat-square)](LICENSE)

[快速下载](#快速下载与上手) · [核心体验](#核心协同体验) · [五套界面画廊](#五套原生界面风格) · [架构与智能选路](#分层架构与智能选路) · [详细架构设计](项目架构设计.md) · [隐私与安全](#隐私与安全设计) · [本地构建](#工程结构与构建验证) · [使用说明](docs/user-guide/PhoneBridge-使用说明.txt)

<br />

<img src="docs/assets/hero-showcase.png" alt="PhoneBridge Windows 11 与 Android 双端协同总览" width="100%" />

</div>

---

## 为什么选择 PhoneBridge？

大多数跨设备协同工具要么绑定特定手机品牌电脑管家，要么强制登录云账号中转隐私通知与剪贴板。**PhoneBridge** 专为个人主力 **Android 10+ 手机** 与 **Windows 11 x64 电脑** 打造：

- **零云端、零账号、零后台外联**：固定唯一 **1 对 1 双向 TLS（mTLS）加密绑定**，全部业务通信 100% 纯本地点对点直传，零后台外网请求；仅当用户在设置页主动点击「检查更新」时发起一次只读 GitHub Releases 版本查询。
- **三层高速优先选路 + 5 GHz 无线直连**：通知、验证码与 `< 256 KiB` 微小批次秒走低功耗常驻蓝牙；只要同路由 LAN 或已就绪 Wi-Fi Direct 在线，所有文件与剪贴板一律优先走高速通道；仅蓝牙在线时 `256 KiB–5 MiB` 自动唤醒 **5 GHz 非持久直连涡轮**（超时无缝回退蓝牙流水线），并通过套接字级网络隔离保持手机 **5G 蜂窝与 VPN 照常在线**。
- **真正不打断工作的桌面体验**：Windows 悬浮卡片全程无焦点（`WS_EX_NOACTIVATE`），打字、写代码、全屏游戏绝不抢焦点；双端共享同一套 **Rust 会话与协议核心**，兼具原生性能与内存安全。

<p align="center">
  <img src="docs/assets/bento-overview.png" alt="PhoneBridge 九大核心能力一览" width="94%" />
</p>

---

## 快速下载与上手

前往右侧 [**Releases 页面**](https://github.com/Reedemer431/PhoneBridge/releases/latest) 或点击下方文件名一键下载最新正式包：

| 平台 | 最新正式包（点击直下） | 系统要求与说明 | SHA-256 校验值 |
| --- | --- | --- | --- |
| **Windows 11 x64** | [**`PhoneBridge-2.3.2.2-win-x64.zip`**](https://github.com/Reedemer431/PhoneBridge/releases/download/v2.3.4/PhoneBridge-2.3.2.2-win-x64.zip) | Windows 11 x64 便携版（v2.3.2.2 · 静态链接运行时，解压双击 `PhoneBridge.Desktop.exe` 即用） | `F5DE86936A10325C3C0603BD555DDF68128BDB3F82220D3C54B6EE87B4884767` |
| **Android 10+** | [**`PhoneBridge-2.3.4-android.apk`**](https://github.com/Reedemer431/PhoneBridge/releases/download/v2.3.4/PhoneBridge-2.3.4-android.apk) | Android 10–16+（v2.3.4 / `versionCode 39` · `minSdk 29` / 16 KB 页对齐 / 包名 `org.phonebridge.app`） | `111FB971579AF63E171B397141C4EA58B83BF77FA379DD88E2BEEF86049A9E29` |

### 三步完成首次配对

1. **启动电脑端**：解压 Windows 便携包并运行 `PhoneBridge.Desktop.exe`，进入「配对与设备 → 开启扫码配对」（支持蓝牙优先配对或同局域网配对）。
2. **手机端一键授权**：安装并打开 Android 端 `PhoneBridge`，在首页或「通知」页按引导一键直达开启「通知使用权」（若因本地安装触发 Android 13+ 受限提示，应用内已内置**「直达应用信息 / 应用管理列表 · 解除应用限制」**快捷入口）。
3. **扫码即连**：用手机扫描电脑端二维码（或输入 8 位配对码），完成后双端自动建立双向 TLS 身份绑定、同步真实蓝牙设备名，并在后台静默重连守护。

> 详细功能操作与国产 ROM（如 vivo OriginOS 锁屏验证码保护放行、后台保活）设置技巧，请参阅随包附带的 [**《PhoneBridge 使用说明》**](docs/user-guide/PhoneBridge-使用说明.txt)。

---

## 核心协同体验

### 1. 无焦点悬浮通知 & 验证码活卡即用即焚

<p align="center">
  <img src="docs/assets/otp-live-card.png" alt="无焦点悬浮通知与一键复制验证码活卡" width="88%" />
</p>

- **零抢焦点弹窗**：支持桌面四角任意停靠、多卡叠放收展与右键单张速关；出现与点击均不夺取当前输入光标。
- **前导零验证码精准提取**：完整保留 `048291` 等前导零验证码；点击复制自动附带 **Windows 剪贴板历史与云同步排除标记**，卡片关闭或超时立刻从内存销毁（`CARD_EXPIRED`）。
- **熄屏唤醒与锁屏解锁补发**：手机深度休眠收信时自动申请短时唤醒锁并在纯内存中暂存（最多 16 条 / 90 秒 TTL，零落盘），重连瞬间自动补发；支持锁屏遮盖转亮屏解锁 5 分钟窗口内自动提取补发验证码。

### 2. 全场景双向闪传、跨应用拖拽胶囊 & 5G 蜂窝并行

<p align="center">
  <img src="docs/assets/wifi-direct-5g.png" alt="Wi-Fi Direct 大文件闪传与手机 5G 并行在线" width="88%" />
</p>

- **三层高速优先选路与 `256 KiB` 自动涡轮唤醒**：只要同路由 LAN 或已就绪 Wi-Fi Direct 在线，所有文件与剪贴板均优先走高速通道（通知与验证码仍走常驻蓝牙）。仅蓝牙在线时，`< 256 KiB` 微小批次零等待直走蓝牙；`256 KiB–5 MiB` 中等批次支持发送意图静默预热（`DIRECT_PREPARE_V1`）并自动唤醒 Wi-Fi Direct 涡轮，若直连不可用或超时（6,500 ms）则自动无缝回退蓝牙继续送达；`> 5 MiB`（5,242,880 B）超限批次严格仅走 LAN 或直连，**绝不拆批降级塞入蓝牙**。
- **5 GHz 非持久组主与双缓冲高速传输（`DIRECT_ANDROID_GO_5G_V1`）**：电脑有线联网且无线网卡空闲时，可协商由 Android 端创建一次性 5 GHz 非持久 P2P 热点供电脑临时配置接入（不满足条件或失败自动回退 Windows 组主）；电脑端建组严格等待 Preferred IPv4，发送大文件遇直连暂不可用或掉线且蓝牙已认证时在 5 秒冷却后自动单次重试并按原批次断点续传；双端高速套接字申请 4 MiB 收发缓冲并采用双 256 KiB 交替预读/计算 SHA-256 流水线，配合 `Network.bindSocket` 隔离保持手机 **5G 蜂窝与 VPN 照常在线**，直连就绪后由独立控制流保活 300 秒且不受同代蓝牙短暂抖动影响。
- **同向快慢双通道并发、批内 mTLS 复用与蓝牙滑动窗口流水线**：高速链路协商 `LAN_PRIORITY_V1` 后支持同方向「一快（剪贴板 / ≤ 5 MiB）+ 一常规（大文件）」并发传输，传大文件时剪贴板与小图秒发不阻塞；多文件批量发送通过 `LAN_BATCH_STREAM_V1` 在同批内复用 mTLS 数据连接并逐文件独立授权与校验；蓝牙链路协商 `RFCOMM_PIPELINE_V1` 后升级为 16 KiB × 8 滑动窗口流水线，并在 A2DP 播音时自动动态缩窗至 2 块护航听感。
- **系统级快捷投递入口**：
  - **Windows 端**：资源管理器右键菜单「发送到手机」（单文件直发，多文件与文件夹后台自动打包 ZIP 发送）+ 全局剪贴板热键（如 `Ctrl+Shift+V` / 自定义功能键）。
  - **Android 端**：系统分享面板与置顶 **Direct Share** 默认在当前应用上方弹出**三主题传输小窗**（支持暂停/继续/取消、展开全屏或点窗外转后台，并可在设置或小窗底部切换为直达传输页或仅后台静默发），同步支持**通知栏实时进度与队列快捷控制**；同时提供任意应用长按文本**划词菜单「发送到电脑」**与可选**「顶部灵动投递胶囊」**（跨应用长按拖出图片/文件/文字滑至屏幕顶部松手即发）。
- **断点续传、批量进度与手动更新检查**：支持发送端主动暂停（`LAN_PAUSE_V1` 零载荷保活）与跨链路检查点续传；双端支持自定义文件接收目录、批量项数/字节/耗时展示与记录一键打开；双端设置页内置**纯手动只读检查 GitHub 更新**（零后台轮询，遇限流仅回退读取最新发布页跳转地址，更新说明页内浏览并由浏览器打开下载）。

### 3. 电脑实时接收手机音频 & 独立音量隔离

<p align="center">
  <img src="docs/assets/native-audio.png" alt="原生蓝牙 A2DP 手机音频输出到电脑与独立音量滑块" width="88%" />
</p>

- 基于 Windows 11 原生 `AudioPlaybackConnection`（蓝牙 A2DP Sink）与 **Core Audio 会话级音量隔离**。
- 戴一副电脑耳机即可同时听电脑声音与手机音频，支持在双端面板或系统托盘实时调节手机音源专属音量百分比与一键静音，不影响电脑其他软件音量。

---

## 五套原生界面风格

PhoneBridge 采用全原生 UI 技术栈（Windows **WPF** + Android **Jetpack Compose**），在两端共提供 **5 套精心打磨的视觉风格**，并支持对端设备备注改名与实时托盘同步：

### Windows 11 双桌面风格（主窗 + 托盘 + 四角悬浮卡全局联动）

| Apple 柔光玻璃（Soft Glass） | 灵动岛伸缩胶囊（Dynamic Capsule） |
| :---: | :---: |
| <img src="docs/assets/theme-soft-glass.png" alt="Windows Apple 柔光玻璃风格" width="100%" /> | <img src="docs/assets/dynamic-capsule.png" alt="Windows 灵动岛伸缩胶囊风格" width="100%" /> |
| 通透磨砂层级与柔和阴影，清爽融入浅色办公桌面 | 深邃黑金高对比胶囊，悬浮消息支持左键原位伸缩、右键速关 |

### Android 三套原生主题（共用首页 · 传输 · 通知 · 设备四页签）

| 晴屿 · 轻透 | 黑曜 · 脉冲 | 纸笺 · 往来 |
| :---: | :---: | :---: |
| <img src="docs/assets/theme-sunny.png" alt="Android 晴屿轻透主题" width="100%" /> | <img src="docs/assets/theme-obsidian.png" alt="Android 黑曜脉冲主题" width="100%" /> | <img src="docs/assets/theme-paper.png" alt="Android 纸笺往来主题" width="100%" /> |
| 明快海湾蓝白卡片，轻盈通透 | 纯黑 OLED 琥珀脉冲仪表盘 | 温润纸质衬线排版与快捷底栏 |

---

## 分层架构与智能选路

双端通过严格的**三层契约（Wire 线级协议 · Host C ABI/JNI 宿主桥 · UI 状态快照 Schema）**解耦，核心加密帧编解码、会话状态机、配对校验与分块断点续传全部收敛于单一 Rust 核心库 `phonebridge-core`：

```mermaid
flowchart TB
    subgraph WIN["Windows 11 x64 桌面端"]
        WUI["WPF 桌面与无焦点悬浮窗<br/>(windows/src/Desktop)"]
        WHOST["C# 平台宿主 · Bluetooth / LAN / Wi-Fi Direct / CoreAudio<br/>(windows/src/Interop)"]
        WFFI["Rust C ABI 静态桥<br/>(crates/phonebridge-windows)"]
        WUI <-->|"contracts/ui v1"| WHOST
        WHOST <-->|"contracts/host/v1"| WFFI
    end

    CORE["Rust 共享协议与会话核心<br/>(crates/phonebridge-core)<br/>双向 TLS 身份校验 · HELLO 握手 · 选路与断点续传状态机"]

    subgraph AND["Android 10+ 移动端"]
        AJNI["Rust JNI 原生桥 · 16 KB ELF 对齐<br/>(crates/phonebridge-android)"]
        AHOST["Kotlin 平台服务 · RFCOMM / NSD / WifiP2p / SAF / 灵动胶囊<br/>(android/platform & android/app)"]
        AUI["Jetpack Compose 多主题界面<br/>(android/feature/ui)"]
        AUI <-->|"contracts/ui v1"| AHOST
        AHOST <-->|"contracts/host/v1"| AJNI
    end

    WFFI --- CORE
    AJNI --- CORE
    WHOST <==>|"① 常驻蓝牙 RFCOMM (mTLS · RFCOMM_PIPELINE_V1)<br/>通知 · 验证码 · <256 KiB 微批 / 回退流水线 · 直连信令"| AHOST
    WHOST <==>|"② 同路由 LAN / ③ 5 GHz Wi-Fi Direct (mTLS)<br/>高速优先全量文件与剪贴板 · 快慢双通道 · 批内连接复用 (保 5G/VPN)"| AHOST
    WHOST <..->|"④ 原生蓝牙 A2DP Sink + Core Audio 独立音量 (播音动态缩窗护航)"| AHOST
```

---

## 隐私与安全设计

| 安全边界 | 架构级硬约束 |
| --- | --- |
| **唯一 1 对 1 密码学绑定** | 所有业务通道（蓝牙 RFCOMM、常规局域网、Wi-Fi Direct）均强制完成绑定证书**双向 TLS（mTLS）**与会话 `HELLO` 双向校验；设备蓝牙名与备注仅作展示，绝不作为身份凭证。 |
| **纯本地零后台外联** | 业务通信 100% 纯本地点对点，不设任何云服务器、账号体系、崩溃上报或后台外网轮询；局域网发现与直连握手全程仅在本地链路闭合。仅当用户在设置页主动点击「检查更新」或重试时，才向 GitHub Releases 发起一次只读版本查询（不发送设备标识或绑定信息，遇限流时额外读取最新发布页跳转地址）。 |
| **通知与剪贴板零落盘** | 主面板仅在 **RAM 环形缓冲区保留最多 40 条数字脱敏摘要**，软件退出或解绑瞬间清零；严禁任何明文通知、验证码、剪贴板正文或纯内存 `HMAC-SHA256` 派生的临时 Wi-Fi Direct 凭据写入磁盘与日志。 |
| **生产包防篡改剥离** | Release 构建自动剥离全部开发自检入口与模拟网关探针，通过双 ABI ELF `.text` 段逐字节溯源核验与静态 CRT 打包校验。 |

---

## 工程结构与构建验证

```text
PhoneBridge/
├── crates/                   # Rust 共享工作区：phonebridge-core / -windows (C ABI) / -android (JNI)
├── windows/                  # Windows 11 WPF 前端 (Desktop)、C# 平台宿主 (Interop) 与便携包构建脚本 (packaging)
├── android/                  # Android 应用宿主 (app)、Jetpack Compose UI (feature/ui) 与平台服务 (platform)
├── contracts/                # 跨层契约真值源：wire/v1（帧协议与测试向量）、host/v1（C ABI）、ui（状态 Schema）
├── tests/interop/            # 跨语言/跨进程互操作测试夹具与生产 APK / ZIP 二进制防篡改核验脚本
├── docs/                     # 品牌图标母图 (brand/)、主页视觉资源 (assets/) 与离线《使用说明》(user-guide/)
└── 项目架构设计.md             # 分层系统架构、密码学配对、多链路选路与双端实现详述
```

### 本地复现构建与门禁校验（仓库根目录 PowerShell）

```powershell
# 1. Rust 核心工作区单测与跨端 Wire / UI 契约校验
cargo test --workspace --locked
node contracts/wire/v1/check-pairing.mjs
python contracts/wire/v1/check-transfer.py
python contracts/wire/v1/check-direct.py
pwsh -NoProfile -File contracts/ui/check-m2.ps1

# 2. Windows 11 便携 ZIP 正式包构建（自动完成解包逐文件 SHA-256 核验，输出至 target/release/windows/）
pwsh -NoProfile -File ./windows/packaging/Build-Zip.ps1

# 3. Android 双模块单测与 Release 构建（需配置 JAVA_HOME / ANDROID_HOME / NDK 28.2 及签名环境变量）
./android/gradlew.bat -p android :app:testDebugUnitTest :feature:ui:testDebugUnitTest :app:assembleRelease
```

---

## 开源协议

本项目基于 [**GNU General Public License v3.0 (GPL-3.0)**](LICENSE) 开源发布。你可以自由使用、研究、修改和分发本项目源码与构建产物，任何基于本项目的衍生分发作品亦须遵循相同 `GPL-3.0` 协议保持开源并保留原作者版权声明。
