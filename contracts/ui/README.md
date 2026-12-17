# 双端 UI 契约 v1

<a id="m4-demo"></a>

## M4 真机 Demo

**设备选择与链路显示。** Android 在未绑定时可调用 `SELECT_PAIRING_BLUETOOTH_DEVICE` 打开系统选择／关联流程。权限拒绝、取消或找不到电脑时可重试或展开 LAN 兜底，保留旧绑定。宿主以 `binding.selectedBluetoothDeviceRef` 发布本次选择的不透明本地引用，可附 `selectedBluetoothDeviceName` 供用户核对。取消选择、切换目标或结束操作清除旧引用并拒绝迟到回调。引用仅用于当前选择，提交时复核系统关联与操作代际。SUBMIT_QR_PAIRING(qrPayload, bluetoothDeviceRef?) 支持原扫码命令，优先引导蓝牙选择，无蓝牙时尝试原 LAN 候选。SUBMIT_MANUAL_PAIRING(eightDigitCode, bluetoothDeviceRef | address) 恰选一个非空定位字段，选定蓝牙后隐藏地址输入，仅 LAN 兜底要求地址。两种方式均在对应 START 授权下提交。Windows 以 `binding.bluetoothPairingAvailable` 指示当前配对服务实际开放，LAN 列表可空，各路失败分别提示。系统关联完成后仍须完成应用绑定。

保留旧 link.mode 的可达性投影。M4 双路就绪时 LAN_FULL 表示高速路径可用，bluetoothStandbyReady=true 表示 RFCOMM 业务握手也已完成，展示“蓝牙同步通知 · 文件与剪贴板走局域网／无线直连”。此时 activeCapabilities 对应高速路径，蓝牙能力由宿主按 RFCOMM pathId 单独核验。通知与 OTP 优先蓝牙，文件与剪贴板优先高速路径。新字段仅向支持 M4 的网关订阅方发布，旧订阅维持原字段，新命令在旧宿主返回不支持。

| 真机修复 | 宿主与交互要求 |
| --- | --- |
| Windows 左栏 · M4-G | 左栏内容置于高度受窗口约束的垂直滚动区域。默认窗口、缩小高度和系统缩放后，滚轮与键盘均能到达底部“手机音频播到电脑”、静音与整个音量滑块，焦点可见且控件可操作。 |
| Android CodeSlots · M4-G | 单一文本编辑状态保留字符串、选区、光标和输入法组合状态，八格按可用宽度分配，间距计入宽度。仅完整八位 ASCII 数字可提交，保留前导零。窄屏键盘展开时第八格完整可见，中间替换、选区粘贴、连续退格与重输后屏显、光标与提交值一致。 |
| 短信来源 · M4-S + M4-G | `OPEN_PERMISSION_ENTRY(SMS)` 对应 PermissionKey.SMS。宿主在点击时重新查询当前默认短信包，以 `Settings.ACTION_APP_NOTIFICATION_SETTINGS` 和 `Settings.EXTRA_APP_PACKAGE` 精确打开该包的系统通知页。无默认应用、不可解析或启动失败时说明原因并给手动路径，不误开本应用。canOpenSystemEntry 独立于短信读取权限。返回时刷新默认包和可观测状态，跳转成功不代表 OTP 可见。引导用户“开启短信通知和消息类别，如有‘隐藏验证码’请在短信应用或系统通知隐私设置中关闭，再用测试短信核对”。提示关闭隐藏可能暴露验证码，厂商无此选项或系统仍遮盖时据实显示，不承诺解除限制。 |
| 通知来源 · M4-S + M4-G | 新增 Android 网关 `setAppFiltersBatch(preset)`，命令为 `SET_APP_FILTERS_BATCH`。ALL_ON 全开、ALL_OFF 全关、COMMON_ONLY 仅开常用通讯和当前默认短信包，其余关闭。Demo 常用清单为微信（com.tencent.mm）、QQ（com.tencent.mobileqq）、企业微信（com.tencent.wework）、钉钉（com.alibaba.android.rimet），与默认短信包合并去重后取可过滤来源交集，页面列明实际命中。无默认短信包时说明情况。批量针对完整列表，搜索不缩小作用范围，保留单项调整。 |

批量操作由宿主与单项写入串行化，对执行时所有可过滤包计算完整目标，一次事务持久化并原子替换采集端配置，成功仅发布一次完整 revision 和一条汇总反馈。失败保留原持久值及运行配置，仅一次失败提示。幂等重试无重复提示风暴。用 300+ 合成来源验证三个预设、单项交错、写失败回滚及重启一致性，真机验证实际启停转发。

## M1 LIVE 配对与通知

复用 v1 的 binding、permissions、android.appFilters 和既有命令字段。新增的[合成 LIVE 样例](examples.json)同样可被原 v1 schema 读取。配对原文及完整身份校验按[配对 v1](../wire/v1/pairing.md)，错误映射见[宿主 v1](../host/v1/README.md)。

- Windows 成功打开 QR 或手输窗口时发布对应 phase、activeSessionId、lanCandidates 及本地剩余秒数。QR 模式的 qrPayload 是完整可扫描的 URI；手输模式的 manualPairingCode 原样显示八位 ASCII 数字。Android 提交相机原文或八位字符串，按下述 M4 契约指定蓝牙设备或 LAN 端点。相机权限拒绝可打开手输入口。到期、锁窗、取消或进入 PENDING_COMMIT 时同步清除凭据、码与候选字段；重启不得从 UI 快照恢复秘密。
- 本端已有绑定时先展示确认，确认后才调用对应 START 命令并传 overwriteExisting=true。宿主将这一次授权绑定到当前旧槽、操作代际和模式；SUBMIT 只消费该操作。缺同代授权时拒绝并要求重新确认；取消、切源、退出及旧槽变更使授权失效。八位码尝试可在同一有效窗口内重试。旧绑定在本地切换前继续服务；PENDING_COMMIT 仅反映候选事务，禁止把候选 pin、连接或推测的 bindingId 展示为已绑定就绪。仅在 BOUND 暴露已提交 bindingId，且 link.mode 由已就绪的业务路径给出。
- 打开授权入口使用 OPEN_PERMISSION_ENTRY(key)，回到前台重新读取系统状态。应用过滤以 SET_APP_FILTER(packageName,enabled) 更新来源，SET_SUPPRESS_WHEN_UNLOCKED 独立设置亮屏抑制。Windows COPY_OTP(messageId) 只解析当前活卡；关闭、到期、换机、解绑、勿扰撤卡后返回 CARD_EXPIRED。敏感值只用于当前界面或命令，不进入历史与诊断。

[状态、命令及结果的 JSON Schema](ui-v1.schema.json) 定义字段、类型、必填项和枚举值。[双端快照与托盘用例](examples.json) 可直接用于网关测试。JSON 是一致性表示，WPF 与 Compose 可使用本地不可变类型。跨边界使用枚举名称，不传语言枚举序号。可选字段无值时省略，唯一显式可空字段 totalBytes 表示未知总长。

## 订阅与命令

每个网关先提供完整快照，随后按 revision 递增发布完整替换。切换数据源时取消旧订阅、清除旧快照并重新取首帧。Windows 的托盘、面板和卡片管理器订阅同一网关，Android 由服务经 StateFlow 发布。LIVE 模式宿主失联时令 hostConnected=false、link.mode=DISCONNECTED，撤销活卡并清除敏感配对字段。SIMULATED 只反映演示链路。状态／错误提示文本由枚举本地化，按钮可用性按状态派生。

| 暂行类型或字段 | v1 对齐方式 |
| --- | --- |
| SourceMode.LiveHost / LIVE_SERVICE，ServiceConnected | sourceMode=LIVE，hostConnected。场景切换、注入合成通知、模拟扫码和宿主摘要属于本地演示／诊断 |
| PeerPcName / PeerDeviceName，BluetoothAssociated | binding.peerDeviceName；companionAssociated、bluetoothPaired、rfcommIdentityVerified 分列，分别采集。已绑定才填 bindingId。二维码、八位码及其期限仅在当前配对窗口内交付，结束即撤 |
| ActiveTransportLabel、StatusBanner、LastEventNote | link.mode 派生文案；发送／重发／收件／展示计数按本端可观测性填写，未知指标省略。LAN_FULL 和 BLUETOOTH_ONLY 分别表示高速路径已就绪（可同时有蓝牙）和仅 RFCOMM 已就绪。link.activeCapabilities 是当前路径 HELLO_ACK 的能力交集；缺失视为仅基础通知，切换路径时原子替换 |
| 各权限布尔、PermissionChecklistItem、CanOpenSystemSettings | permissions.items 按 key 唯一，granted 表示已满足该项条件，severity 表示产品影响。仅列适用项。canOpenSystemEntry 驱动授权按钮，otpVisibility 来自 Android 实测 |
| BytesTransferred、TotalBytes、DirectionLabel、StatusReason | transfers[].bytesTransferred、totalBytes、direction、reason。按字节计数，已知总长时不得超出。由 phase 和 canCancel 驱动操作按钮。剪贴板 displayName 只用“文本”或“图片”等类别 |
| AudioState / RemoteAudioState | audio 描述 Windows 接收状态；Android 真机缺少可验证状态时省略 audio（见 schema）。音量为整数 0..100，仅在 Windows 已识别专属 Core Audio 会话时 canSetVolume=true。设备或输出变化后先清除能力再重新识别 |
| SuppressWhenScreenUnlocked、DoNotDisturb、RecentSentEvents | android.suppressWhenPhoneUnlocked、windows.doNotDisturb。真实快照只交付脱敏摘要与计数；原型中的 recentSentEvents.otpCode 不进入快照。诊断和命令反馈均不携带正文、OTP、图像或剪贴板片段 |

本地网关分派 schema 中的 command。所有命令在执行时重校验宿主、权限、绑定和对应的当前能力。配对命令若会替换现有绑定，必须经用户确认 overwriteExisting。SEND_FILES.sourceRefs 为本地已授权源（Windows 路径／Android URI），只在发送宿主解析。OPEN_PERMISSION_ENTRY 打开对应系统入口；COPY_OTP、SET_DO_NOT_DISTURB、三个 SET_AUDIO 命令属于 Windows；SUBMIT_QR_PAIRING、SUBMIT_MANUAL_PAIRING、SELECT_PAIRING_BLUETOOTH_DEVICE、SET_SUPPRESS_WHEN_UNLOCKED、SET_APP_FILTER 和 SET_APP_FILTERS_BATCH 属于 Android。无法执行的跨平台命令返回 UNSUPPORTED_FEATURE。Android 原型的 setRemoteAudio* 限于模拟。锁屏不改变 desiredEnabled 或主动释放音频。无法确认专属会话时，音量与静音命令均返回 AUDIO_SESSION_UNAVAILABLE，保留音频连接开关，并在验收记“独立音量未达标”。

成功受理时返回 accepted=true、非空 operationId 和 NONE。立即拒绝时返回 accepted=false 与具体错误码，省略 operationId。异步传输按 operationId 关联快照中的条目，每条 id 单独取消。发布终态后才可移除条目，须向发起方交付一次完成／失败／取消结果，即使主面板已关闭。失败条目的 reason 为具体非 NONE 错误。后台工作绑定受理时的对端代号，重配不得转发给新对端。

## 手动连接控制

双端 `link.manuallyDisconnected` 为可选布尔字段，缺省等同于 `false`。为 `true` 时，`link.mode` 为 `DISCONNECTED`，当前业务能力为空，蓝牙备用链路尚未就绪。已绑定摘要卡片显示「连接」。字段为 `false` 且链路已就绪时显示「断开连接」，链路尚未就绪时显示「取消连接」。

双端已绑定宿主接受 `SET_CONNECTION_ENABLED(enabled)`。载荷只包含命令名和布尔值 `enabled`。「断开连接」和「取消连接」均发送 `false`，关闭现有业务链路，停止发起或接受新的业务连接，并关闭无线直连。保留绑定标识、配对密钥及文件检查点。文件暂停时沿用 `PAUSED_DISCONNECTED` 和 `LINK_UNAVAILABLE`，Windows 音频实际状态变为 `OFF`，保留 `audio.desiredEnabled`。

「连接」发送 `true`，恢复自动建链及入站监听。命令受理与链路就绪分别由回执和后续快照表示。链路重新认证后按原文件检查点续传，Windows 按已保存的音频开关恢复监听。重复提交同一开关值幂等，换绑或解绑时恢复默认连接策略。无有效已提交绑定时返回 `DEVICE_UNBOUND`。

## 托盘、面板与分享入口的发送规则

Windows 托盘与面板及 Android 面板共用 SEND_CLIPBOARD（无载荷）。SEND_FILES 接受一次选择的全部 sourceRefs，双端面板／分享入口按同一规则发送。已绑定且 link.mode 为 LAN_FULL 或 BLUETOOTH_ONLY 时可点；未绑定或 DISCONNECTED 时置灰。打开菜单不读剪贴板、不预估内容大小。点击后宿主复核原绑定、最新路由、协商能力与整次操作的实际大小。Windows 在 STA 读取同一次剪贴板快照，Android 在已获焦界面读取。

| 发起或切换时的状态 | SEND_CLIPBOARD / SEND_FILES 的处理 |
| --- | --- |
| 未绑定／已绑定但无就绪路径 | 分别返回 DEVICE_UNBOUND／LINK_UNAVAILABLE（“设备未连接”）。若原绑定已被替换，终止旧操作 |
| LAN_FULL | 所有大小的文件和剪贴板都优先走已协商 LAN_TRANSFER 的高速路径 |
| BLUETOOTH_ONLY，已协商 RFCOMM_SMALL_TRANSFER | 显示“当前为蓝牙连接，支持通知、剪贴板与 ≤5 MiB 文件（大文件可用局域网或无线直连）”。发送按钮可点，宿主核算整批。多选合计、单文件、UTF-8 文本或最终 PNG ≤5,242,880 字节均可发送 |
| 仅蓝牙，已知总长超限或未知流读到第 5,242,881 个累计字节 | 可用直连时先按下文协商，蓝牙零 OFFER。无高速能力时拒绝或以 FAILED 结束整个操作，reason 为 BLUETOOTH_SIZE_LIMIT_EXCEEDED，提示“本次发送超过 5 MiB，需局域网连接”。不部分发送，不把额度按文件重置 |
| 仅蓝牙，旧对端／探针未协商小额传输 | 点击返回 UNSUPPORTED_FEATURE，提示“对端尚不支持蓝牙文件与剪贴板传输”，保留通知能力。功能文案按实际协商结果显示 |
| 在途 LAN 文件所在批次超限或总长仍未知，降级到仅蓝牙 | 进入 PAUSED_BLUETOOTH_ONLY，reason=LAN_REQUIRED，提示“等待局域网恢复”。暂停保留已写进度，新发的小额操作可单独完成 |

面板与托盘按同一份快照更新。菜单已弹出后 LAN 消失，若 RFCOMM 就绪按蓝牙规则重新判定；若双路皆断返回 LINK_UNAVAILABLE。超过大小上限与未连接使用不同错误及文案。

| 在主面板关闭时操作 | 宿主结果与用户反馈 |
| --- | --- |
| 菜单弹出后路由切换 | 取数前及发 OFFER 前按上表重新判定；原绑定失效终止操作 |
| 无格式，或仅有零长度纯文本 | CLIPBOARD_EMPTY。空白字符是有效文本，逐字符保留 |
| 仅文件引用、HTML 或其他不支持格式 | CLIPBOARD_UNSUPPORTED_FORMAT。文件引用优先判为文件，即使系统同时给出路径文本也提示走文件入口。其余混合格式优先选有效位图，再选非空纯文本 |
| 剪贴板暂被占用 | 有限次短暂重试后仍无法读取则返回 CLIPBOARD_BUSY，提示稍后重试 |
| 当前为纯文本／位图 | 以 text/plain;charset=utf-8 或 image/png 按当前首选路径发送。通过 OFFER 后可显示“正在发送”，对端 COMMITTED 后显示“已发送到手机”。传输途中失败按实际 reason 提示 |

托盘以短时非激活卡片显示成功或失败原因，保持面板关闭。勿扰时更新托盘图标提示文字，直到下一次操作结果覆盖。反馈只含操作结果。验证时从同一个编辑器触发菜单，比较菜单关闭后的前台 HWND 和输入连续性，再在手机上核对文本／像素内容。

## 通知的所有权

Windows 收件宿主单独发布活卡事件，含 messageId、seq、appName、sender?、preview?、otp? 和本机收件时间。正文及字符串 OTP 只在当前卡片展示期间可访问。COPY_OTP 只传 messageId，由宿主验证活卡且号码可复制后在 STA 写入剪贴板及历史／云同步排除标记。关闭、过期、撤卡、解绑或退出时同步撤销 ID 并释放活卡数据。迟到的复制请求返回 CARD_EXPIRED。历史最多 40 条，仅留 RAM 中的接收时间、来源、图标及脱敏后的发送者／极短摘要（时间用带时区的 ISO 8601）；严禁通过历史重新显示或复制验证码。勿扰／亮屏抑制时直接生成摘要。文件完成卡片只接收本地已提交对象的引用。

## 其余错误映射

| code | 触发条件 |
| --- | --- |
| HOST_NOT_CONNECTED | 本地服务或宿主不可调用，统一原 SERVICE_NOT_CONNECTED |
| PERMISSION_REQUIRED | 缺少当前操作所需的系统授权，含旧 CAMERA_PERMISSION_DENIED；相机拒权时提供手输入口 |
| INVALID_PAIRING_CODE / PAIRING_ATTEMPTS_EXCEEDED | 配对码错误／当前窗口次数耗尽 |
| DEVICE_UNBOUND / SESSION_MISMATCH | 无有效绑定／命令引用的绑定或会话已失效 |
| NO_SPACE / LINK_UNAVAILABLE | 收件空间不足／活动传输失去链路。文件可进入暂停，剪贴板失败后需用户重发 |
| PROTOCOL_VERSION_INCOMPATIBLE / UNSUPPORTED_FEATURE | 主版本不兼容／缺少能力或不支持该命令 |
| INVALID_ARGUMENT / INVALID_FRAME / QUEUE_FULL / PLATFORM_ERROR | 调用参数错误／协议内容非法／队列已满／系统操作失败。用户文案不包含原始参数或平台异常载荷 |

## M2 LIVE 入口、队列和收件卡片

Windows 11 的多文件拖放及文件选择、Android 文件选择与 ACTION_SEND／ACTION_SEND_MULTIPLE 都以一次 SEND_FILES(sourceRefs) 表示一次用户操作。Android 将分享的 EXTRA_TEXT 固定为临时 UTF-8 文本源，图片／文件 EXTRA_STREAM 或 ClipData 按选择顺序去重并保留读取授权，同一选择只提交一次。显式分享按文件用途发送；主动读取系统剪贴板使用无参 SEND_CLIPBOARD。Windows 面板与托盘共用此命令。打开选择器时捕获绑定代际，返回时校验 LIVE 与绑定，命令提交前复核路径、能力和整批额度。URI、文本、路径和图像只在宿主内解析。

accepted 仅表示受理。每个快照用 operationId 关联整批、id 标识条目。bytesTransferred／totalBytes 是精确非负 64 位字节计数，未知总长为 null；按有效写入／确认进度显示，≤ 已知总长。CANCEL_TRANSFER(transferId) 作用于该条目，提交竞争由接收端裁决。两路均断时文件 PAUSED_DISCONNECTED + LINK_UNAVAILABLE；仅蓝牙且不能承载原批时 PAUSED_BLUETOOTH_ONLY + LAN_REQUIRED。宿主在路径重新协商后自动按查询与检查点恢复，UI 用同一 id 更新 IN_PROGRESS；失权时 SOURCE_RESELECT_REQUIRED，提示重新选择。成功提交才转 COMPLETED。

双端 `DELETE_TRANSFER_RECORD(transferId)` 可将已完成、失败或已取消的条目从本机传输列表中移除。排队、进行中和暂停的条目保留，调用返回 `INVALID_ARGUMENT`。删除记录保留已接收或发送的文件、协议回执和同批任务。

**2.0 网关扩展（本地类型扩展，不影响严格 v1 JSON Schema 兼容投影）。** 双端出站文件条目在蓝牙路径或已协商 `LAN_PAUSE_V1` 的高速路径上暴露 `canPause` 与 `userPaused`，支持通过扩展网关 `pauseTransfer(transferId, paused)`（Windows `ITransferPauseGateway`／Android `AndroidPhoneBridgeGateway.pauseTransfer`）在块边界暂停或继续发送，入站条目、剪贴板或未协商路径返回 `UNSUPPORTED_FEATURE`。Android 网关另提供 `setForwarding(enabled)`（新通知转发总开关）与 `setBluetoothBackup(enabled)`（蓝牙备用连接偏好开关），本机自定义电脑备注优先于读取/缓存的系统蓝牙名称展示。

Windows 顶部的「仅蓝牙」提示可主动关闭。该操作仅影响当前蓝牙连接期间的提示，恢复常规局域网或断开后再次进入仅蓝牙时会重新显示。Windows 扫码和手输配对区共用「本机蓝牙名称」，名称从 Windows 本机蓝牙无线电读取。

Windows 完成卡片仅对本机已提交的入站文件显示“打开文件”／“打开所在目录”。分别提交 OPEN_RECEIVED_FILE(transferId)／OPEN_RECEIVED_FOLDER(transferId)。宿主按当前绑定的本地提交回执解析同一对象或其父目录；失效卡片或对象返回 CARD_EXPIRED。命令不接受路径或 URI。勿扰仍继续收件，点击按钮才启动外部查看器。

## 2.1 本地设备与收件操作

严格 v1 快照继续使用原有字段。以下本地命令仅在支持对应操作的宿主启用，旧宿主可返回 UNSUPPORTED_FEATURE。Windows 的 IDesktopPreferences、Android 的 ReceiveLocationActions 直接连接本机选择器和存储服务。路径、树授权和文件 Uri 均不进入 JSON 快照、分享快捷方式或日志。

- Windows 的 RENAME_PHONE(bindingId, alias) 和 RESET_PHONE_NAME 在打开编辑器时捕获绑定，保存或重置时复核同一代绑定。过滤控制字符后允许 1–32 个字符。自定义备注优先于当前或缓存的已验证设备蓝牙名，均只用于展示，未读取到名称时显示「我的手机」。Android 本地备注同步至绑定专属 Direct Share 目标。
- 双端 CHOOSE_RECEIVE_DIRECTORY 和 RESET_RECEIVE_DIRECTORY 分别启动系统选择器和恢复默认。Windows OPEN_RECEIVE_DIRECTORY 打开当前目录。Windows 的 ReceiveDirectory 和 Android 的 label、savedLocation 仅供本地界面显示。每个文件独立固定接收目录，续传使用原始检查点。Android 自定义目录失权时用 PERMISSION_REQUIRED 提示重新授权或恢复默认。
- OPEN_RECEIVED_FILE 和 OPEN_RECEIVED_FOLDER 在两端都只接收 transferId，限当前绑定已提交的入站文件。Windows 根据最终路径和文件标识定位，Android 使用最终 Uri、原始树及只读查看授权，目录直达不可用时提示原位置并尝试系统下载页。
- Android 的系统分享和窗口拖放复用 SEND_FILES 的整批预检与后台队列。只含文字的选择按临时文本发送，混合内容使用内存文本源。快捷方式标识按绑定隔离，入队前及异步预检后复核同一绑定，拒绝、取消和终态释放临时源。顶部胶囊是否展示目标由系统决定。

## M3 无线直连闪传

本地网关以可选扩展订阅 subscribeDirectV1（或平台等价接口）区分消费方；旧订阅继续投影原 schema 的字段和错误集，直连就绪按普通 LAN_FULL 展示。扩展订阅必须提供完整快照并沿用原 revision 顺序。已支持的宿主以 direct.supported 和错误区分缺硬件与权限／运行时故障；没有扩展入口的宿主仍可提供原订阅。

新增可选 link.direct={supported,phase,errorCode} 和双端面板命令 SET_WIFI_DIRECT_ENABLED(enabled)。这是一次会话开／关，初始 OFF，不持久化开关或凭据。旧快照缺该字段时隐藏入口；严格 v1 客户端继续订阅旧投影，宿主仅向显式支持直连扩展的本地订阅方发布新字段、命令及错误。旧网关收到新命令返回 UNSUPPORTED_FEATURE。supported 表示本端具有平台控制器及能力；新操作还须在点击时检查有效绑定、认证 RFCOMM 能力交集和路由，不能将常规 LAN 上缺少蓝牙能力标识解释为断网。

OFF → NEGOTIATING → JOINING（可能等待系统确认）→ AUTHENTICATING → READY。READY 时 link.mode=LAN_FULL 且 activeCapabilities 含 LAN_TRANSFER；此前沿用当前已认证路径。启动命令成功表示操作已受理。用户关闭立即撤销当代并返回 OFF，重复关闭幂等。失败转 FAILED 并保留可重试原因；重试产生新 ID。常规 LAN 已就绪时继续走常规 LAN，无需另开 GO。拒绝后仅经用户重试重新请求。普通快照、脱敏提示、UI 历史及诊断均不得含 SSID、口令或候选 IP／端口；直连时省略可选 peerAddress。常规 LAN、蓝牙 ≤5 MiB 和音频开关独立可用。

Windows 在正式建链时尝试开启 Wi-Fi。Android 先尝试一次开启，受限时由前台主界面或透明分享、投递页打开 Wi-Fi 面板，期间保留邀请和分享入口，面板返回后收尾。手机发起的中批在纯后台、取消或超时时回退蓝牙，其他需入网的邀请可经通知进入面板。用户打开 Wi-Fi 后直接继续原邀请，系统需要入网确认时继续按系统提示操作。取消、过期、断开或常规局域网就绪会撤销等待。Android 的「正在建立」随直连状态结束，一次性操作提示自动消失。

移动数据开启时，Android 优先请求并确认可上网的蜂窝网络，再加入电脑的仅本地热点。直连期间保留蜂窝网络请求，文件仍绑定电脑热点的套接字，系统管理其他应用的默认上网网络。蜂窝网络不可用时，仅在原有网络可以保留或手机原本离线的情况下继续。P2P 不触发上网冲突。仅 Specifier 缺少可上网蜂窝且不支持并发 STA、原有唯一上网 Wi-Fi 丢失满 10,000 ms 时提示 `DIRECT_INTERNET_CONFLICT`，恢复即撤销。READY 后蓝牙短暂丢失不改变高速可用状态。手机使用既有的 `JOIN_UNAVAILABLE` 通知 Windows，局域网传输和原检查点可继续使用。

| 平台事件／DIRECT_END.code | UI errorCode 与面板行为 |
| --- | --- |
| NO_ADAPTER / WIFI_OFF / LEGACY_UNSUPPORTED | DIRECT_NO_ADAPTER / DIRECT_WIFI_OFF / DIRECT_LEGACY_UNSUPPORTED。分别提示缺少无线网卡、请打开 Wi-Fi、驱动不支持 Legacy AP。 |
| BUSY / EXPIRED | DIRECT_BUSY / DIRECT_EXPIRED。提示资源被占用（含系统移动热点）或本次连接已过期，可重新发起。 |
| JOIN_DECLINED / JOIN_UNAVAILABLE | DIRECT_JOIN_DECLINED / DIRECT_JOIN_UNAVAILABLE。明确取消时提示已取消；Android 若只提供 onUnavailable，提示“未连接，可能已取消或网络不可用”，保留重试入口。 |
| PERMISSION_REQUIRED / AUTH_FAILED / LINK_LOST | PERMISSION_REQUIRED / SESSION_MISMATCH / LINK_UNAVAILABLE。显示所需权限、身份核验失败或链路已断；原批保留检查点。 |
| CLOSED / IDLE | OFF、NONE。主动关闭或空闲释放。缺少协议能力使用 UNSUPPORTED_FEATURE，未绑定命令返回 DEVICE_UNBOUND。 |

协商手机 5 GHz 组主时，建组和无线关联仍显示建链过程，只有双向认证和 HELLO 完成才显示已就绪。前台分享或投递页可直接打开系统 Wi-Fi 面板，后台中批无法引导时恢复蓝牙。

仅蓝牙时，小于 256 KiB 的批次直接发送。256 KiB 至 5 MiB（含）符合条件时自动请求直连，冷启动最多等待 6,500 ms。高速先就绪就走高速，建链早败立即恢复蓝牙发送，均不展示阻塞性错误。RFCOMM_PIPELINE_V1 是该路径的可选能力。仅蓝牙预检超限或总长仍未知时保持整批零 OFFER。具备直连条件时提示“正在建立无线直连”，取消或失败可提示“等待直连或局域网恢复”。进度与完成始终来自已认证传输队列。[协议与时序](../wire/v1/direct.md)


### 2.3 多任务与批次

transfers[].batch 为可选摘要，在同方向、同 operationId 的活动条目和最后结束条目显示。count 是声明项数，completed 只计已提交项，bytes 是各项确认偏移之和，total 未知时省略。elapsedMs 仅整批结束时给出，从首项入队或接收起算，含暂停。速率、暂停、校验、建链状态仍为宿主本地显示字段。ETA 用批次剩余字节除以当前条目速度，未知总长省略。
