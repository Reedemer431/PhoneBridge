# 控制协议 v1

通知基线为 1.0。文件与剪贴板使用 [1.1 传输字段字典、数据握手与恢复](transfer.md)。

可选 wire 1.2 扩展在已认证 RFCOMM 上分别协商 `RFCOMM_PIPELINE_V1` 和 [Wi-Fi Direct 专属直连](direct.md)。常规 LAN 和原 1.0／1.1 对端继续按原能力交集工作。

M1 首次扫码、八位码 SPAKE2 互认和绑定事务恢复使用独立的[配对连接](pairing.md)与[互通向量](pairing-vectors.json)。完成提交后重新建立以下业务控制连接。

本契约适用于完成双向 TLS 且已核验唯一绑定身份的控制流。Android 发起连接，每条 LAN／RFCOMM 路径各自握手。身份验证失败直接关闭，发现结果不能作为收件授权。[共享测试向量](vectors.json)

## 字节布局

| 偏移 | 长度 | 值 |
| --- | --- | --- |
| 0 | 4 | 无符号大端 N，计入种类字节及载荷，整帧长 4 + N |
| 4 | 1 | 0x01 控制 JSON，0x02 数据块，0x04 批内条目结束（协商 LAN_BATCH_STREAM_V1），0x03 独立 LAN 数据流暂停保活头（仅协商 `LAN_PAUSE_V1` 时有效） |
| 5 | N − 1 | 控制帧为单个无 BOM 的 UTF-8 JSON 对象，无结束符。数据块为 16 字节 RFC 顺序 UUID、8 字节无符号大端偏移、原始数据（依路径上限见下表） |

| 连接 / 种类 | 载荷字节 | 长度前缀 N |
| --- | --- | --- |
| LAN 控制 / 0x01 | UTF-8 JSON 1..32768 | 2..32769 |
| RFCOMM / 0x01 | UTF-8 JSON 1..8192 | 2..8193 |
| 独立 LAN 数据流 / 0x02 | 原始数据 1..262144，另加 24 字节块头 | 26..262169 |
| 独立 LAN 数据流 / 0x03（`LAN_PAUSE_V1`） | 零原始数据，仅 24 字节块头（当前条目 UUID + 当前偏移） | 25 |
| 仅协商 RFCOMM_SMALL_TRANSFER / 0x02 | 原始数据 1..8192，另加 24 字节块头 | 26..8217 |
| 同时协商 RFCOMM_PIPELINE_V1 / 0x02 | 原始数据 1..16384，另加 24 字节块头 | 26..16409 |

先读四字节 N 及种类，再按路径、能力和种类校验，之后才分配／读取余下 N−1 字节。禁止在 LAN 控制流接收数据块。在 RFCOMM 上，同一 TLS 字节流可依次出现控制帧和数据帧，解码器须支持半帧和粘帧。边界处 EOF 表示流结束，帧内 EOF、非法长度、种类或 UTF-8、重复键、非法类型均拒收并关闭该路径。JSON 的大小以实际编码字节数计，截短 preview、sender 时保留完整 Unicode 字符及 otp。

## 消息字典

顶层均含整数 `v`（主版本）和区分大小写的字符串 `type`。下表列出的字段均必需，带 ? 可省略。发送端省略无值可选字段，接收端也接受其值为 null。字段顺序无意义。标识符比较区分大小写，bindingId 为 1..128 UTF-8 字节的不透明串，epoch 和 messageId 为非零 UUID，文本采用小写带连字符形式。seq 为 1..2⁶⁴−1 的十进制 JSON 整数，按整数精确读取，耗尽后更换发送代号。握手的 minor 是非负 32 位整数，capabilities 是无重复的字符串数组。

| type / 方向 | 字段 | 接收动作 |
| --- | --- | --- |
| HELLO 手机 → PC | bindingId, senderEpoch, minor, capabilities | 检查绑定及手机进程代号，协商次版本取两端较小值，能力取交集 |
| HELLO_ACK PC → 手机 | bindingId, senderEpoch, receiverEpoch, minor, capabilities | 回显 HELLO 的绑定与发送代号，附 PC 本进程代号及协商结果。手机验证返回值在提议范围内 |
| NOTIFICATION 手机 → PC（协商反向能力后亦可 PC → 手机） | bindingId, senderEpoch, receiverEpoch, messageId, seq, body | 检查当前路径上下文和重放窗口，在共享串行收件箱登记后决定弹卡或仅记脱敏摘要 |
| ACK 接收端 → 原发送端 | bindingId, senderEpoch, receiverEpoch, messageId, seq | 原样回显原通知的五个标识字段。仅匹配同一上下文的已发送项才出队；重复 ACK 无副作用 |
| ERROR 双向 | body.code, body.retryable；版本错误另含 body.supportedMajor, body.receivedMajor | 在关闭路径前尽力送出一次，收到 ERROR 不回 ERROR |

v1.0 的必需能力为 `NOTIFICATION_ACK`。未知可选能力不回显。缺少必需能力或未知业务消息用 `UNSUPPORTED_FEATURE`（retryable=false）拒收；未完成握手、方向错误、绑定或 epoch 不匹配均不得产生业务事件。新次版本可增加可选字段，接收端忽略未知字段。收到陌生主版本的 HELLO 时只读稳定头，返回本端主版本的 ERROR 并关闭，任何一端均不得进入就绪态。收到陌生主版本 ERROR 时本地映射版本不兼容并关闭。绑定后自动建立并维持 RFCOMM，通知、OTP 和对应 ACK 优先使用该路径。常规 LAN 可在蓝牙不可用时接替，重连按原 ID／序号去重。高速路径就绪不拆蓝牙。手机音频由系统 A2DP 承载，开关与专属音量由 Windows 控制。握手与绑定成功后才发布对应 LinkState。

能力按当前认证路径协商。可选标识 `RFCOMM_SMALL_TRANSFER` 只在 RFCOMM 的 HELLO 中提议，协商 minor ≥ 1 且双方均支持并回显后，才允许两端发起 OFFER 和交织 0x02。未协商时维持通知链路，拒绝小额传输为 UNSUPPORTED_FEATURE。仅 wire 1.2 的 RFCOMM 可再提议 `RFCOMM_PIPELINE_V1`。只有在同一路径协商了 `RFCOMM_SMALL_TRANSFER` 且双方提议并回显流水线时才放宽数据块上限。直连能力单独协商。旧端未回显时维持 8 KiB 单块停等，1.0 与 1.1 向量不变。M0 探针只需声明已实现能力。可选 `REVERSE_NOTIFICATION` 允许 PC 发送通知与验证码、手机回 ACK；反向业务帧的 senderEpoch 取 PC 进程代号、receiverEpoch 取手机进程代号。两方向各自维护序号、重试及去重窗口。M0 的通知闭环仍按手机 → PC 复验。

body.appId（1..255 UTF-8 字节）、appName（1..256）和 suppressPopup（布尔）必需。sender? 最多 512 字节，preview? 最多 12288 字节，iconRef? 是已预加载的 RAM 图标引用（1..128 字节），缺图可回退。otp? 匹配 `^[0-9]{4,8}$`，为字符串，禁止整数、空串及填补位数。遮盖、过期或不确定时省略。勿扰或 suppressPopup 为真时只生成脱敏摘要。新通知才生成一次收件事件，ACK 表示登记，允许本次没有卡片。

丢 ACK 时以原 messageId、seq 和 epoch 重发，可换已就绪路径。手机仅在 RAM 保留待确认项（最多 256 条、最长 60 秒），PC 以绑定和两端 epoch 为域跨路径共享最近 1024 个序号的窗口。窗口内同一对 ID／序号再次到达只回 ACK，冲突拒收，滑出窗口的旧帧丢弃。对端进程换代立即废止旧路径、待确认项和去重上下文，迟到的旧代号无效。解绑和退出清空。

用户主动发起的 PhoneBridge 测试通知可携带 `body.testId`（每次生成的 UUID）。电脑首次登记后仍按原规则回 ACK。处理该测试卡片后，可用同一绑定、双端 epoch、messageId 和 seq 再发一个 ACK，附上 testId 和 popupResult（CARD_REQUESTED、DESKTOP_DND 或 PHONE_UNLOCKED）。手机只将匹配本次测试的回执用于诊断。只收到普通 ACK 时显示电脑已收件，弹窗状态未知。重复 ACK 不重复记账。

仅在 minor ≥ 1 的 LAN（含已认证 Wi-Fi Direct）同时提议并回显 `LAN_TRANSFER` 与 `LAN_PRIORITY_V1` 时，允许[每方向一快一常规](transfer.md)。该能力独立于暂停、直连引导及蓝牙流水线。RFCOMM 不提议或回显该能力。缺失时保持单流。

LAN_BATCH_STREAM_V1 仅在 LAN_TRANSFER 上独立交集，条目结束帧 N=25。RFCOMM 1.2 可在 WIFI_DIRECT_BOOTSTRAP 基础上独立协商 [DIRECT_ANDROID_GO_5G_V1](direct.md)，只改变组主角色和中批引导提示。也可独立协商 [DIRECT_PREPARE_V1](direct.md)。

## 双端复验

读取 vectors.json 中各项的 payload，按文件中的键序紧凑序列化（无空格、无 ASCII 转义、UTF-8），前置 prefixAndKindHex 对应的五个字节。两端解码也须接受不同键序及合法空白。各用独立连接执行以下步骤。

1. 用 hello 与 helloAck 建立上下文。发送 notification，丢弃首个 ack，再发同一通知并交付第二个 ack。应收两次、弹一次、发两次 ACK、待确认数归零，复制值逐字符等于 `002718`。
2. 在新认证路径发送 incompatibleHello，预期 versionError。两端显示 `PROTOCOL_VERSION_INCOMPATIBLE`，业务帧计数为零。
3. 在 RFCOMM 使用 bluetoothHello／bluetoothHelloAck，核对 RFCOMM_SMALL_TRANSFER 出现在交集。改用仅含 NOTIFICATION_ACK 的 hello／helloAck 时，通知仍可投递，文件命令返回 UNSUPPORTED_FEATURE。
4. [传输边界样例](transfer-boundaries.json) 中 dataFrames 的前五字节为十六进制。构造独立数据流或已协商的 RFCOMM 流，补入有效 transferId、偏移与 rawBytes 个合成字节，校验 allowed。operations 中 sourceLengths 是一次蓝牙操作的各项字节数；null 为未知，observedLengths 是实际读到的大小。expectedOffers 是该批发出的 OFFER 数，超限时 OFFER 与数据块均为零。fallback 按 originalBytes 判断蓝牙资格，acknowledgedBytes 只用于记录已确认偏移。

## 文件与剪贴板选路

每次新操作在发 OFFER 前重查当前绑定与就绪路径。只要常规 LAN 或 READY 的 Wi-Fi Direct 已协商 LAN_TRANSFER，所有文件与剪贴板优先走该高速路径的独立数据流。仅蓝牙可用时，整批小于 256 KiB 直接走已协商小额传输的 RFCOMM，256 KiB 至 5 MiB（含）自动尝试直连，直连不可用、失败或等待满 6,500 ms 立即回退蓝牙。超限或总长无法证实只走高速路径。选用 RFCOMM 时，双方直接在该流上 OFFER → ACCEPT → 0x02 → FINISH → COMMITTED。零长文件直接 FINISH。数据块须属于同路径、同绑定且已 ACCEPT 的 transferId。FINISH 校验实际长度及 SHA-256，COMMITTED 才表示发布成功。提交重试与取消裁决详见 [transfer.md](transfer.md) 与 [项目架构设计.md](../../../项目架构设计.md)。剪贴板不跨进程恢复，接收不触发反向发送。

### 蓝牙整批额度

- 一次用户操作对应一个 batchId（单项也占一批），按方向独立计量。上限 **5,242,880 字节，含等号**。普通文件按源字节，剪贴板按最终 UTF-8 或 PNG 字节。计算所有条目总和，不计 TLS、帧头、重试、文件名或进度报文。大于上限时拒绝整批，禁止自动拆批。
- 发送方在第一份 OFFER 前核算整批。无法得知总长或源可能改变时，对待发内容做有界预读／固定源，计到剩余额度加一个字节即停止，停止蓝牙发送。按[直连协商](direct.md)保留可恢复源并选择高速路径；没有可用增强路径时返回 BLUETOOTH_SIZE_LIMIT_EXCEEDED。剪贴板仅在 RAM 准备。不得因后续未知条目超限而先行发送前几个文件。
- RFCOMM 的每个 OFFER 顶层必带 batchId、transferId（UUID）、itemIndex（从 0 开始）、itemCount（正整数）、totalBytes（本项实长）、batchTotalBytes（本次总长）。字节数均为非负整数。所有 OFFER 使用相同的批次声明。接收端在接受数据前核齐整批元数据，索引唯一且连续、各项和等于声明且 ≤5,242,880；按 transferId 返回 ACCEPT(offset)。发送方可连续投递该批各 OFFER，不能等待第一个 ACCEPT 才投第二个 OFFER。超限整批 REJECT，body.code=BLUETOOTH_SIZE_LIMIT_EXCEEDED；元数据矛盾返回 INVALID_FRAME。蓝牙同一发送方向顺序处理批次。
- 对每个块验证顺序偏移与 ACCEPT 范围，只有有效新数据才增加已写计数。按条目及批次剩余额度在写入前比较，任何超限即停收、通知对端 CANCEL（带 batchId 和 body.code）、清理未发布临时项。重复 OFFER／回执按批次和条目标识幂等处理。
- LAN 中断时按**原批次总长**判定。大于 5 MiB 或无法证明整批在限内的文件进入等待 LAN 的暂停态，即使只剩一字节也不得将数据块写入 RFCOMM。LAN 恢复后按检查点续传。允许用户在此期间另行发起蓝牙小额操作。已开始的蓝牙小批次可在原路径完成；LAN 恢复后仍按业务与整批大小选路。

### 控制优先与 A2DP 共存

每个方向只有一个帧写器。每次开始新帧时先取待发的 NOTIFICATION、ACK、CANCEL、PING/PONG 和其他控制帧，再取一个已获发送额度的 0x02；已开始的帧完整写完。不得预排多个块到 socket／TLS 写队列。CANCEL 立即撤销相应未发块。FINISH 仅在数据已写完后入队。控制帧不消耗数据额度。

协商 `RFCOMM_PIPELINE_V1` 后，每方向跨批次最多 8 个未确认块（128 KiB）。以已写偏移减已确认偏移计算在途字节。仅在蓝牙音频实际播放时缩至 2 块并在块间微节流，已有在途块等待确认，不重发。接收端每写满 32 KiB 或写完条目即合并回传 PROGRESS。未协商则保持 8 KiB × 1，每块回执。等待额度和节流期间仍处理控制队列。详见 [传输与恢复](transfer.md)。
