# Wi-Fi Direct 专属直连 · wire 1.2

协商能力为 `WIFI_DIRECT_BOOTSTRAP`。双方仅在支持本扩展的已绑定 RFCOMM 业务路径 HELLO／ACK 中声明并取交集。minor ≥ 2、双方 pin 已核验、当前绑定和 pathId 仍有效才可收发下表 0x01 帧；沿用 RFCOMM 8192 字节 JSON 上限、重复键拒绝和通知优先规则。缺少能力或老版本时不发送新消息，沿用原 5 MiB 限制与 LAN 等待。直连就绪后控制与数据仍使用既有 LAN_TRANSFER 1.1，不增加业务身份或文件协议。

每帧公共字段为 v=1、type、bindingId、senderEpoch、receiverEpoch、requestId。epoch 按本帧实际方向填写；requestId 是每次协商新生成的非零小写 UUID。所有帧仅限本次 RFCOMM 路径和代际，禁止跨绑定／旧路径重放。下表字段均为顶层必填，字段集封闭。仅下述协商扩展允许额外字段。

| type | 方向和额外字段 | 语义 |
| --- | --- | --- |
| DIRECT_REQUEST | Android → Windows；reason 为 LARGE_BATCH、PAUSED_BATCH 或 USER | 申请建链。仅当前已认证、已协商直连的 RFCOMM 路径上由用户手动开启的 USER 与电脑本机手动开启等效，解除上次关闭或拒绝引起的自动抑制和重试冷却。自动批次、预热和旧路径均不得解除抑制。Windows 本机触发时可直接发 DIRECT_OFFER。 |
| DIRECT_GO | Windows → Android，ssid、passphrase、ttlSeconds | 仅双方协商 DIRECT_ANDROID_GO_5G_V1 时可发。与 OFFER 使用相同的凭据语法和 120 秒时限，禁止携带候选地址。 |
| DIRECT_OFFER | Windows → Android；ssid、passphrase、candidates、ttlSeconds | 当前绑定的一次性入网邀请。ssid 为 `DIRECT-PB-` 加 12 个小写十六进制字符；密码为 24 字节无填充 base64url（32 字符）。Windows 对已确认绑定在纯内存中用 `HMAC-SHA256`（基于 `bindingId`、小写双端指纹与进程内整型轮换计数，初值 0，仅 `AUTH_FAILED` 时自增）确定性派生同绑定稳定的 SSID/密码，临时缓冲区使用后与解绑/退出时立即清零，严禁落盘或写日志（无种子测试桩回退密码学随机）。candidates 为 1..4 个互异的 {ip,port}，ip 为本次 Windows 直连接口的 IPv4 单播字面量，port 为整数 1..65535。ttlSeconds 固定 120。 |
| DIRECT_END | 双向；code 为下列终止原因之一 | 结束对应协商或活动会话，停止使用该代凭据并释放资源；不回送 END。 |

终止原因：CLOSED（手动／正常结束）、IDLE、EXPIRED、BUSY、NO_ADAPTER、WIFI_OFF、LEGACY_UNSUPPORTED、JOIN_DECLINED、JOIN_UNAVAILABLE、PERMISSION_REQUIRED、AUTH_FAILED、LINK_LOST。消息不含平台自由文本。Windows 为单次绑定只持有一个活动 ID。重复请求不重新生成凭据、不延长期限；重复邀请不触发二次系统请求。不同 ID 并发时 Windows 保留已有 ID，对新请求回 BUSY；Android 接受 Windows 当前邀请，迟到的其他 ID 终止帧不得关闭已选会话。当期已结束 ID 在当前控制路径内不得复用。

发端从发布时起、收端从首次收到邀请时起按单调时钟限时，发端截止是最终上限。只有通过邀请对应的直连接口上的双向 TLS、绑定 pin、HELLO 与 LAN_TRANSFER 才结束入网计时。未经认证的客户端不得消费邀请、获得文件或延长时限。成功后拒绝新入网会话，GO 在活动会话期间保持可用；数据连接继续使用原单次 DATA_OPEN 授权。禁止将 Wi-Fi 密码作为业务身份。物理关联或取得 IP 均不能标记 READY。候选必须属于本次 Network 的直连前缀且由 Windows 直连接口实际持有；拒绝默认路由、组播、回环、广播、未指定地址和其他接口。控制连接和所有数据连接使用同一指定接口／Network。

所有文件和剪贴板优先走已就绪常规 LAN 或 READY 的 Wi-Fi Direct。RFCOMM 保持常驻，通知和 OTP 优先走蓝牙。仅蓝牙时按整批决定是否发起直连。

- 小于 256 KiB 直接走蓝牙。256 KiB 至 5 MiB（含）在协商本能力、硬件和权限允许、未手动抑制且不处于失败冷却期时尝试提速。Android 复用 DIRECT_REQUEST 的 LARGE_BATCH，Windows 可直接发邀请。最多暂缓蓝牙 OFFER 6,500 ms，高速先就绪即使用高速，前提不满足、建链失败或超时则立即唤醒队列，使用已协商的蓝牙流水线或旧端停等。该批不进入 PAUSED_BLUETOOTH_ONLY。已发 OFFER 的批次不因迟到的 READY 而重复投递。双端冷却分级统一为：`CLOSED` / `IDLE` 零冷却（0 s）；瞬态失败（`JOIN_UNAVAILABLE`、`EXPIRED`、`LINK_LOST`、`BUSY`、`WIFI_OFF`、`INTERNET_CONFLICT`）冷却 5,000 ms（5 s）；权限/硬件/认证失败（`PERMISSION_REQUIRED`、`NO_ADAPTER`、`LEGACY_UNSUPPORTED`、`AUTH_FAILED`）冷却 30,000 ms（30 s）；`JOIN_DECLINED` 置位自动抑制直至用户手动开启。
- 超过 5 MiB 或总长不能证明在限内时保留高速等待语义，未知流在额度加一字节处停止蓝牙预检，保留可重开源或已读前缀以便高速发送，不能恢复源时要求重选。超限批次直连失败或用户拒绝时保留暂停状态，禁止自动反复弹窗。已暂停批次沿用 batchId、transferId，经 QUERY、前缀校验、ACCEPT 和新数据授权续传；蓝牙不发送超限批次前缀。丢直连时按同一检查点语义退回常规 LAN／蓝牙。

手动或真实批次需要建链时，Windows 在 Wi-Fi 关闭时申请射频访问并尝试开启，最多轮询 2,500 ms。选择器预热不打开射频。Windows 每 40 ms 检查一次 GO 接口，最长约 20 秒，禁用 ICS。Android 尝试一次系统开启，受限时由已恢复的主界面或分享、投递页打开系统面板。手机主动发出的中批在后台无法引导、用户取消或超时时恢复蓝牙。大批保留高速等待，允许用户通过通知继续。

### 可选的 Android 5 GHz 组主

仅双方在同一已认证 RFCOMM 路径的 HELLO 与 ACK 中协商 `DIRECT_ANDROID_GO_5G_V1` 和 `WIFI_DIRECT_BOOTSTRAP` 后启用。仅在此交集下，Windows 发出的 DIRECT_GO 和 DIRECT_OFFER 可附带 `turbo: true`，用于区分电脑发起的中等批次。未开 Wi-Fi 时有前台就引导，无前台或拒绝就立即恢复蓝牙。此提示不影响大小限制和认证。

1. Windows 有带网关的有线网络且仅有一张空闲无线网卡时，可以在正式触发后先发 DIRECT_GO。使用同一邀请 ID，组主 SSID 最后一位十六进制数异或 8 以区分角色。Android 仅在没有既有组时创建非持久 5 GHz 组，核对组主身份、组名、频率和本地 p2p 接口，2,500 ms 内就绪以 DIRECT_REQUEST.reason = GO_READY 回复，否则 GO_SKIP。只在该 ID 的 DIRECT_GO 阶段处理应答。手机仅在认证就绪后按绑定记住成功的 5 GHz 频率，15 分钟内下次建组可优先复用一次，系统拒绝时允许改用频段选择，不持久化。
2. Windows 等待应答最多 3,200 ms。仅对仍未关联的网卡使用临时 WPA2 配置，检查匹配的临时连接、信道、地址与路由，最长轮询 7,200 ms。首次扫描结束仍未关联时只在同一预算内重试一次。Windows 仍负责发送 DIRECT_OFFER、监听、认证和数据授权。Android 核对邀请、凭据、直连前缀并按套接字隔离，有 VPN 且无 Network 时首次 TCP 连接限时 400 ms。
3. 无能力、组建失败或入网超时走原 Windows GO。已提议时使用原 ID 和不同角色的 SSID，手机释放临时组。若入网后首次连接报 JOIN_UNAVAILABLE，非中批在结束旧 ID 后可重试一次 Windows GO。手机建组失败后，常规自动尝试冷却 15 分钟，手动重试可重置。若电脑建组也返回 JOIN_UNAVAILABLE，等待中的超限批次可在下述唯一一次恢复时提前复查手机建组条件。仍要求已协商能力、有线上网和空闲网卡。手机组主认证就绪后清除该角色的冷却。已就绪后的链路丢失不记作组建失败。认证失败不重试，断开时只释放本次临时连接。旧端不接收扩展字段、帧或应答。

### Windows 组主

Android 优先尝试非持久 P2P（`enablePersistentMode(false)`），支持时优选 5 GHz，无进展预算 2,500 ms。只有此前无组、已受理且非组主时才兼容脱敏名称，`p2p*` 与常规 LAN 发现隔离。匹配同接口 Network 后优先 `bindSocket`，否则绑定本地 IPv4。无业务载荷的 TCP 探测不消费邀请，最多 1,200 ms，有活动 VPN 且无匹配 Network 时最多 400 ms。失败即并行清理旧 Channel 并用同一邀请发起 `WifiNetworkSpecifier`，仅绑定本次 Network 的套接字。已有可上网蜂窝时无需等待，否则最多等 2,500 ms。绑定期间按默认网络句柄与传输类型在内存记忆 VPN 下无进展或无句柄探测失败，15 分钟内复用 Specifier，环境改变后重新尝试 P2P。

P2P 不触发上网冲突。Specifier 下有可上网蜂窝或支持并发 STA 即保留连接，单独丢失 VALIDATED 或 VPN 标志不触发冲突。原有唯一上网 Wi-Fi 持续丢失满 10,000 ms 才主动保护，恢复即撤销。期间请求低延迟 Wi-Fi 锁，关闭幂等释放。禁止修改进程默认网络。

### Windows 等待高速通道的批次

协商期间丢失 RFCOMM 按 LINK_LOST 结束旧邀请。协商或传输遇到 LINK_LOST、JOIN_UNAVAILABLE、BUSY 时，Windows 在冷却 5 秒后，用新邀请 ID 自动重试一次。仅当仍有大批次或未知总长批次等待高速、常规 LAN 尚未恢复、同一绑定的当前 RFCOMM 已认证并协商直连、用户未关闭或拒绝时才可发起。协商中沿用原邀请到期时间，已就绪后断链或冷却期间新提交的大批次拥有新的 120 秒恢复窗口。蓝牙和直连同时断开时，窗口内等待蓝牙重新认证。取消、关闭、拒绝、权限或认证失败、过期及恢复再次失败均不循环邀请。完成恢复并空闲后，新批次可以独立恢复。新高速路径必须重新认证，按原批次和条目 ID 查询、验证断点并签发新数据授权。蓝牙不传超限文件。

完成 mTLS、绑定指纹及 HELLO 并进入 READY 后，蓝牙路径丢失或同代重连不影响直连及在途文件。新控制路径不得复用旧邀请 ID 发送结束帧。直连本身断开、用户关闭、换代或解绑仍独立释放。传输、待提交与回执恢复期间不计空闲。无业务连续 300 秒由 Windows 终止，心跳不续期。关闭、建链失败、空闲、换绑／解绑或进程退出时双方独立执行幂等清理，无需等待对端：停止广播，关闭连接和监听器，注销 NetworkCallback，释放 Network 请求，清除内存中 SSID／密码和候选。凭据禁止持久化、日志、诊断转储、剪贴板或 UI 历史。静态向量仅含公开合成数据。[测试向量](direct-vectors.json) · [静态校验](check-direct.py)

## 2.3 发送准备

租约的获取与释放按同一工作队列的入队顺序生效。未升级为正式请求的准备失败或取消，不触发冷却，也不发送 `DIRECT_END`。升级后，Windows 监听端口占用按 `BUSY` 处理，地址失效按 `JOIN_UNAVAILABLE` 处理。若已有手机端正式请求，结束帧沿用该请求的 ID。中批立即回退，超限或总长未知的批次继续等待高速连接。

仅在已绑定的 RFCOMM 1.2 双方同时协商 WIFI_DIRECT_BOOTSTRAP 与 DIRECT_PREPARE_V1 时，允许手机发送四种新增 DIRECT_REQUEST.reason。PREPARE 登记选择器/预检需求，未协商手机组主时可静默启动 Windows GO，协商后推迟到确认批次再选角色，RELEASE 按相同 requestId 释放；Android 以串行引用计数多租约维护（0→1 发 PREPARE，仅最后一个租约释放 1→0 且未被正式请求接管时发 RELEASE，正式请求或断链即清空租约集）。两者不占邀请仲裁状态，不携带文件或凭据。KEEP 按当前邀请 ID 将预热转为手动使用，不另起仲裁。WARM_BATCH 保留用于协议兼容。双端发送入口均按整批真实大小门控预热升级：仅 `< 256 KiB` 微批释放静默预热且零 `DIRECT_OFFER`、零冷却；`256 KiB..=5 MiB` 或 `> 5 MiB` 才升级发邀请。纯预热在未进入 `READY` 时最多保留 15 秒；一旦进入 `READY` 即清除预热标志，严格按 300 秒（5 分钟）空闲保活。正式发送按实际建链时间扣减 6,500 ms。未协商时手机只沿用原正式请求。
