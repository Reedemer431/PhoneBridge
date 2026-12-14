# 应用图标 · F 石墨 × 银白

2026-12-12，PhoneBridge 2.0 已接入方案 F，两端保留原名称和应用标识。

![F 方案的石墨色圆角底上，白色与银灰色线条相接成波形](icon-f-preview.png)

## 设计源文件

[icon-f.svg](icon-f.svg) 是两端图标的母图。安装 Node.js 和 sharp 后运行 `node docs/brand/export-icons.cjs` 可重新导出 Windows 多尺寸 ICO、窗口标志、MSIX PNG 和 Android 自适应图标前景。如果修改母图的渐变或波形，还需同步 Android 的 [渐变背景](../../android/app/src/main/res/drawable/launcher_graphite.xml)和[单色通知图标](../../android/app/src/main/res/drawable/ic_status_wave.xml)。

| 图层 | 规格 |
| --- | --- |
| 石墨底色 | 从左上角的 `#464A52` 渐变至 `#17191F`，渐变终点位于画布宽度的 43.84%、高度的 89.88% |
| 左上波形 | 纯白 `#FFFFFF`，先绘制 |
| 右下波形 | 银灰 `#ADB5C1`，后绘制，圆头覆盖白色线条的末端 |
| 几何 | 100 × 100 画布，圆角半径 24，线宽 13，圆形端点。按比例缩放，不加文字、外框或投影 |

## 2.0 接入与验证

- Windows 便携版与 [MSIX 打包脚本](../../windows/packaging/Build-Msix.ps1)共用母图。[ICO](../../windows/src/Desktop/Assets/PhoneBridge.ico)包含 16、20、24、32、40、48、64、96、128、256 px。已核对 16 px 波形、解压后 EXE 的图标、窗口品牌图及 MSIX 内的 44、50、150 px 文件。托盘仍按系统小图标尺寸加载同一份 ICO。
- Android 的[自适应图标](../../android/app/src/main/res/mipmap-anydpi-v26/ic_launcher.xml)由全幅渐变和独立波形组成。导出脚本校验 432 px 前景内所有非透明像素均落在直径 66 dp 安全区内。连接服务、无线直连提示和测试通知采用单色波形。转发来源保持不变。[裁切与通知图标预览](../../target/v2/android-masks.png)
- Windows 实际任务栏、系统托盘、MSIX 安装与 Android 真机启动器、状态栏已接入统一图标母图。正式安装包下载见 [GitHub Releases](https://github.com/Reedemer431/PhoneBridge/releases/latest)。

## 2.1 Android 通知与分享

状态栏使用无描边的白色实心波形，主题图标的 monochrome 层复用该轮廓并向内缩进 12.5%。导出脚本同时生成 mdpi 至 xxxhdpi 的 48、72、96、144、192 px 启动图标（`ic_launcher` 与 `ic_launcher_pb2`）和 256 px 分享图标资源。连接、直连请求与测试通知仅设置单色状态栏小图标 `ic_status_wave`，不设置 `largeIcon`，避免右侧出现重复缩略图方块；`AndroidManifest.xml` 中 `<application>` 及各导出入口均指向新命名的 `mipmap/ic_launcher_pb2`（保留 `mipmap/ic_launcher` 占住原资源 ID `0x7f080000`），以变更应用图标资源 ID 击穿系统通知中心缓存。分享快捷目标采用石墨底波形，分享状态使用短提示，不另建常驻通知。
