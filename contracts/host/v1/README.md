# Windows C ABI 与 Android JNI 1.0

## M1 正式宿主接线

配对属于持有 CNG／Keystore、TLS 连接和绑定日志的平台服务。它消费[配对 v1 报文](../../wire/v1/pairing.md)，向 UI 实现已有命令和状态接口。Windows `IPhoneBridgeUiGateway` 由宿主注入，Android `AndroidPhoneBridgeGateway` 由 Activity／服务装配；原 LAN 扫码入口为 `submitQrPairing(qrPayload)`，手输为 `submitManualPairing(address,eightDigitCode)`。两端的本地 START 操作记录模式、槽代号与覆盖授权，CANCEL 按事务阶段执行。M4 增加未绑定时的系统设备选择与蓝牙提交入口，设备引用由平台网关解析。配对专用服务、TLS 和恢复遵循配对 v1，禁止把候选流注册为业务 pathId。正式业务同时维护 RFCOMM 与高速路径，按通知与传输批次分别调度。短信设置与原子过滤由 Android 平台实现，接口见 [M4 UI](../../ui/README.md#m4-demo)，无需变更 C ABI／JNI。具体协程、C# 内部方法和密码库由 Sol 选择。

| 工作与时机 | 宿主边界与现有调用 |
| --- | --- |
| 打开配对窗口、验证凭据、准备／提交／恢复 | 平台配对服务处理专用连接及用户槽的本地原子写。QR、八位码、证书私钥和事务日志不传入通知句柄。仅配对失败时使用下表的 UI 映射。 |
| 新绑定与业务重连 | create/register 绑定当前 bindingId。在独立业务连接核验提交状态、对端完整 pin、TLS 握手后调用 Windows `pb_session_authenticated_v1` 或 Android `authenticatedV1`。同一绑定重连复用会话，分配新 pathId，HELLO 完成再发布对应链路状态。换绑定则新建会话与 epoch。 |
| 发送、接收 | Android 过滤／提取后传 `enqueueNotificationV1`，以 `tickV1` 驱动首发和重试。两端把单个完整业务帧传入 receive，按回调的 pathId 发 SEND_FRAME。Windows 仅对 FIRST_NOTIFICATION 生成活卡或静默摘要，Android 以 ACKED 更新待确认状态。 |
| 解绑、换机、退出 | 先从路由表原子撤销旧代号，停止旧 I/O、tick 及新提交；在控制线程执行下文 unregister 屏障再 destroy，清空旧延迟 UI 工作、活卡和队列。单条路径断开只 disconnect。迟到回调及重连任务必须校验绑定代际。 |

| 配对结果 | UI v1 code 与状态 |
| --- | --- |
| INVALID_PAIRING_CODE / PAIRING_ATTEMPTS_EXCEEDED | 同名 UI 码；Windows 发布剩余次数，锁窗置 0 并撤下敏感字段 |
| PAIR_WINDOW_EXPIRED / PAIR_REJECTED | SESSION_MISMATCH；分别提示“配对窗口已过期，请重新打开”／“配对身份或事务不匹配” |
| INVALID_FRAME / PROTOCOL_VERSION_INCOMPATIBLE | 同名 UI 码；后者区分配对协议版本与 host ABI 版本 |
| 本地取消／撤权／宿主失联／传输中断 | 正常取消返回 NONE；后三者分别映射 PERMISSION_REQUIRED、HOST_NOT_CONNECTED、LINK_UNAVAILABLE。已发 READY 的事务保留待恢复状态 |

上述接线使用已有 1.0 的会话、通知和屏障签名；ABI 查询仍为 `0x00010000`，不增加 C 导出、JNI 描述符或 pb_status。运行时分别检查 ABI 与配对端点支持情况。

[Windows 头文件](phonebridge.h) 与下表的 JVM 描述符定义 Sol 的实现目标。两个宿主按同一[字节协议](../../wire/v1/README.md)驱动共享核心。M0 通知会话中 Windows 接收、Android 发送。现有两个探针入口均在进程内运行。

## 版本与入口

Windows 从包内加载匹配架构的 phonebridge_windows.dll，P/Invoke 使用 Cdecl、ExactSpelling。size_t / uintptr_t 按进程指针宽度封送，SafeHandle 管理非零会话令牌，HWND 为借用 IntPtr。Android 加载 phonebridge_android。ABI 版本为 (major << 16) | minor，当前 0x00010000，与 wire.v、UI 版本独立。创建会话前核对主版本及所需的最低次版本。库未载入报告 HOST_NOT_CONNECTED，ABI／必要入口不兼容报告 PROTOCOL_VERSION_INCOMPATIBLE 并标记层次 host。破坏性变更另设 v2 名称。

Kotlin 对象 org.phonebridge.platform.NativeSession 提供下列实例 native 方法。Int 返回值使用头文件的 pb_status_v1，abiVersionV1 除外。回调为同包 SessionListener 接口实例上的普通方法。时间取本机单调时钟。

| 方法 | JVM 描述符 | 语义 |
| --- | --- | --- |
| abiVersionV1 | ()I | 读取 ABI 版本 |
| createV1 | ([B[J)I | UTF-8 bindingId，outHandle 为长度 1 的 LongArray |
| registerV1 | (JLorg/phonebridge/platform/SessionListener;)I | 注册一个监听器 |
| authenticatedV1 / disconnectV1 | (JIJ)I | handle、link、pathId |
| receiveV1 | (JIJ[B)I | handle、link、pathId、单个完整 wire 帧（含前缀） |
| enqueueNotificationV1 | (J[B)I | 已过滤的 NOTIFICATION.body UTF-8 JSON，由核心分配序号和 ID |
| tickV1 | (J)I | 驱动首发、重发和到期清理。手机宿主在入队、换路及重试或到期点调用 |
| unregisterV1 / destroyV1 | (J)I | 停止回调／最终释放 |
| SessionListener.onEventV1 | (IIJ[B)V | kind、link、pathId、payload |

保留 Windows pb_platform_probe_v1() 和 org.phonebridge.platform.NativeProbe.runLocalV1()J。结果最低四个字节依次为接收数、展示数、产生 ACK 数、待确认数，位 32/33 分别为前导零保留／拒绝高主版本。失败返回 0。既有 pb_card_* 签名及 0、−1、−2、−3 状态值见头文件；foreground 返回当前借用 HWND（可为空）。卡片操作在 HWND 所属 STA 调用，copy_otp 的长度为 UTF-16 单元数 4..8，digits 仅在调用期间借用。UI 的 COPY_OTP 先按活卡 ID 检查寿命，再执行底层写入。

## 会话、载荷与线程

1. create 复制当前绑定代号（1..128 UTF-8 字节），成功写一个新的不透明令牌，失败将可写 out 槽清零。JNI jlong 为正令牌，Windows 0 为无效。令牌按代区分，销毁后旧值返回 PB_INVALID_HANDLE，不得命中新会话或解引用已释放内存。
2. 每个会话允许一个有效注册。注册后才可输入事件。平台为每个实际 TLS 连接分配新的正 int64 pathId（会话内递增），link=1 LAN 或 2 RFCOMM。双向认证且绑定匹配后才调用 authenticated。新连接替换同路旧 pathId，迟到的 receive／disconnect 返回 PB_SESSION_MISMATCH。输出必须交给指定 pathId 的流。disconnect 使这一连接失效，解绑更换整个会话。
3. receive 按流顺序输入一帧。返回时已完成校验、串行状态迁移并安排输出。每个会话在一条后台派发队列按产生顺序回调。kind=1 SEND_FRAME 返回含前缀的帧，由平台写入对应 TLS 流。kind=2 FIRST_NOTIFICATION 返回已验证的完整 NOTIFICATION JSON（无前缀），首次收件才产生，宿主据 suppressPopup 及本地勿扰生成摘要或展示活卡。kind=3 ACKED 返回实际移除待发项的完整 ACK JSON。重复通知可再次触发 SEND_FRAME(ACK)。若返回 PB_UNSUPPORTED_VERSION 且已安排 SEND_FRAME(ERROR)，在关闭路径前尽力写出。宿主按有效 HELLO_ACK 的收发推进对应路径的就绪状态，断开即时撤销。
4. C 输入是调用方拥有的连续可读字节，无 NUL 终止要求。非零长度须有有效指针，异步消费须在返回前复制。C 输出仅有调用方提供的 out 槽和回调期间借用的只读字节视图，回调返回即失效，禁止跨堆释放。JNI 输入用 ByteArray，Rust 在调用期读／复制并释放借用。回调给新的 JVM ByteArray，可移交协程。文件内容不经过 UI 回调。临时正文和 OTP 不进入可回放事件流、日志或快照。
5. 回调在后台执行，不持会话锁。WPF 复制必要数据后投递 Dispatcher，Android 投递服务协程。C# 保持委托与 user 上下文的强引用；JNI 保存 JavaVM 和 listener GlobalRef，按需附着线程，仅在当前线程使用 JNIEnv，释放局部引用并分离自行附着的线程。回调不得等待 UI 线程。Rust panic 在每个外部入口拦截。托管桥捕获回调异常；JNI 回调抛异常时清理待决异常、停止派发并标记宿主失败，经本地状态源报告 PLATFORM_ERROR。

## 注销、解绑与退出

宿主先禁止新调用，停止平台 I/O／定时器，等待已进入的宿主调用结束。随后在控制线程 unregister：原子关闭新回调，取消未派发项并等待在途回调返回。返回成功后保证不会再回调；重复注销成功。宿主按会话代号丢弃此前已投递到 Dispatcher／协程的旧任务，撤销活卡并清除临时数据。此时才可释放委托、上下文或 GlobalRef，最后 destroy 一次。已注销的句柄不能重新注册。destroy 对仍在注册的有效句柄也执行同一屏障；创建后尚未注册可直接销毁。重复 destroy 返回 PB_INVALID_HANDLE。关闭期间的工作调用返回 PB_CLOSING 或 PB_INVALID_HANDLE。从本会话回调内误调 unregister 或 destroy 须立即返回 PB_INVALID_ARGUMENT。宿主通过 SafeHandle 或服务生命周期确保只释放一次。

## 错误映射

| 返回值 | 宿主／核心含义 | 上送 UI |
| --- | --- | --- |
| 0 | 成功；探针和版本查询另有值布局 | NONE |
| −1 / −2 / −3 | 参数、长度或注册次序错误／系统失败或 panic／剪贴板暂被占用 | INVALID_ARGUMENT / PLATFORM_ERROR / CLIPBOARD_BUSY |
| −4 / −5 | 句柄无效／正在注销或已注销 | HOST_NOT_CONNECTED |
| −6 | InvalidFrame、InvalidNotification、Direction、SequenceConflict | INVALID_FRAME |
| −7 | UnsupportedVersion | PROTOCOL_VERSION_INCOMPATIBLE |
| −8 / −9 | SessionMismatch、过期路径／Unauthenticated（拒绝业务） | SESSION_MISMATCH；无绑定时网关直接返回 DEVICE_UNBOUND |
| −10 / −11 | QueueFull／Offline 或传输 I/O 断开 | QUEUE_FULL / LINK_UNAVAILABLE。蓝牙超限由传输网关映射 BLUETOOTH_SIZE_LIMIT_EXCEEDED；已开始的大批次等待 LAN 恢复时状态原因为 LAN_REQUIRED |
| −12 | 未协商的能力 | UNSUPPORTED_FEATURE |

权限、空间、活卡过期、空剪贴板、不支持的格式及专属音量会话缺失由执行该操作的平台网关按 [UI 契约](../../ui/README.md) 返回。

## M2 传输协调器（可选入口）

M3 的新增入口见文末“直连宿主桥接”。M2 的创建方式及已有调用签名保持兼容。

保留 ABI_VERSION=0x00010000、原 create/register 和监听器描述符。原创建方式仅通告通知能力。正式宿主先检查所需导出／native 方法，再显式创建传输会话；缺少扩展时沿用通知入口，传输返回 UNSUPPORTED_FEATURE。support 是位掩码，1=LAN、2=RFCOMM，允许 1、2、3；0 或未知位返回 PB_INVALID_ARGUMENT。仅启用已装配源、收件及认证数据路径的能力。

| C 导出（完整签名见头文件） | NativeSession 方法与描述符 | 调用内容 |
| --- | --- | --- |
| pb_session_create_transfer_v1 | createTransferV1 ([BI[J)I | bindingId UTF-8、support、outHandle；生命周期同 createV1 |
| pb_session_queue_transfer_frame_v1 | queueTransferFrameV1 (JIJ[B)I | handle、link、当前控制 pathId、含长度与 0x01 的完整控制帧。核心复核方向、能力及 epoch，成功安排 SEND_FRAME。 |

pb_event_fn_v1／onEventV1(IIJ[B)V 继续使用原派发与注销屏障。kind=4 TRANSFER_CONTROL 为通过上下文校验的完整入站 0x01，kind=5 TRANSFER_BLOCK 为协商后 RFCOMM 的完整入站 0x02（均含前缀）。宿主协调器仍须验证 OFFER 状态、offset、额度及授权。队列 API 仅接传输控制帧；RFCOMM 出站块由协调器交给同路唯一写器，服从控制优先与单块额度。独立 LAN 数据流由宿主完成 mTLS、DATA_OPEN／OK 和分块 I/O，不传给控制会话 receive。文件数据不进入 UI 事件。

### 平台流接口

以下为两端适配器必须实现的操作语义，调用方是平台传输协调器；Windows 使用文件句柄，Android 使用 ContentResolver／文件描述符。签名中的 u64 保持精确，结果为成功值或下表错误。源、目标及缓冲在调用方所属进程管理。按条目串行 I/O，等待块写入完成才复用缓冲，控制读取独立运行。

| 操作 | 输入、返回值与持久边界 |
| --- | --- |
| openSource(sourceRef) → source | 固定源标识、授权、可定位性及可选长度。read(buffer) → count，0 为 EOF，短读有效；seek(offset) 或重新打开后从零读取。续传重算 prefixSha256，比较原源标识后再定位。 |
| openStage(bindingId,batchId,transferId,metadata) → sink | 同卷私有暂存／MediaStore pending，按 ID 找回同一对象。write_at(offset,bytes)、truncate(length)、sync()、current_length() → u64、sha256_prefix(length) → 32 字节。连续写入前检查空间、范围和剩余额度。 |
| persist_checkpoint(offset,prefixSha256) | sync 后原子记入绑定、条目、源身份及检查点；恢复时校验已持久化长度及摘要，截除多出的尾部。 |
| persist_intent(receipt)、publish(receipt)、persist_receipt(receipt) | receipt 含条目、大小、整项 SHA-256；平台日志另关联绑定、批和预留的本机目标。Windows 清理展示名并同卷无覆盖发布至系统 Downloads 已知文件夹的 PhoneBridge 子目录；Android 在 Download/PhoneBridge/ 清除 IS_PENDING。重复 publish 核实原目标。回执持久后才回 COMMITTED。 |
| discard(reason)、close() | 释放缓冲、句柄及短时 URI 授权，清理未发布暂存。剪贴板仅使用当次进程资源，Android 图片短时私有 URI 在退出或到期清理。 |

传输业务错误使用 wire body.code 和 UI reason，现有 pb_status 数值保持兼容。INVALID_FRAME、SESSION_MISMATCH、UNSUPPORTED_FEATURE、QUEUE_FULL 复用上表。空间耗尽 → NO_SPACE，最终哈希不符 → HASH_MISMATCH，源变化 → SOURCE_CHANGED，无法恢复授权 → SOURCE_RESELECT_REQUIRED，取消 → CANCELED，其他平台 I/O → PLATFORM_ERROR。已识别断线走 LINK_UNAVAILABLE 暂停逻辑。整批超限拒绝为 BLUETOOTH_SIZE_LIMIT_EXCEEDED；原批等待 LAN 为 LAN_REQUIRED。剪贴板空、格式不支持、占用分别为 CLIPBOARD_EMPTY、CLIPBOARD_UNSUPPORTED_FORMAT、CLIPBOARD_BUSY。

## M3 直连宿主桥接（可选入口）

ABI 版本与原有枚举数值保持不变。两端动态探测可选入口；仅在核心、平台控制器和调用方均支持时创建直连会话并通告 WIFI_DIRECT_BOOTSTRAP。旧宿主使用原构造器；原传输帧入口仍只接 1.1 业务。新增符号的签名见 [phonebridge.h](phonebridge.h)。

| Windows / Android JNI | 调用约定 |
| --- | --- |
| pb_session_create_direct_v1 / createDirectV1 ([BI[J)I | bindingId 与 outHandle 生命周期同 createTransferV1。transfer_support 必须为 3（同时装配 LAN 与 RFCOMM），否则 PB_INVALID_ARGUMENT。新增能力只在 RFCOMM 的 1.2 HELLO 中提议。 |
| pb_session_queue_direct_frame_v1 / queueDirectFrameV1 (JJ[B)I | handle、当前 RFCOMM pathId、含大端长度及 0x01 的完整帧。队列前以及写出前校验活跃绑定、路径代际、方向、双方 epoch、minor 与能力。旧代回 SESSION_MISMATCH，缺能力回 UNSUPPORTED_FEATURE。 |
| PB_DIRECT_CONTROL=6 / onEventV1(kind=6,link=2,pathId,bytes) | 仅将已验证的 DIRECT 帧交平台协调器。出站沿用 PB_SEND_FRAME；两类回调含凭据时均属秘密缓冲，仅在有效回调或受控短时 RAM 队列内消费。完成、丢弃、注销及失败时清理副本，禁止通用事件追踪、持久队列和 UI 转发。 |

平台协调器按 binding、pathId、requestId 串行处理系统结果。Windows 负责启停 GO、选择 GO 本地 IP、接口限定监听；Android 负责 requestNetwork 的回调注册、控制及每个数据 socket 的逐个 bindSocket、释放请求。Android 端在可用 Network 的链路属性上复核候选可达；连接之前检查绑定，在连接后核对本地接口，任何失配都关闭。新直连控制流经 pin 校验后以 PB_LAN 和独立 pathId 接入原 HELLO；直连和普通 LAN 的来源由宿主保存，旧 pathId 的事件不覆盖新路由。宿主仅把脱敏的 supported、phase、errorCode 投影给 UI。标准的 LAN 独立数据连接、单次令牌、检查点与文件提交继续沿用 1.1。退出或撤销时先失效本代，释放广播、监听、请求及 socket 后完成注销屏障。硬件和系统错误映射见 [UI v1](../../ui/README.md)。
