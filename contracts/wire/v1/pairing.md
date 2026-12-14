# 配对与唯一绑定事务 · pairing v1

本契约用于 Android（A，发起方）和 Windows（B，监听方）的首次绑定、换机和恢复。LAN 配对端口与配对专用 RFCOMM 服务承载本页帧。已绑定业务入口继续使用 [wire v1](README.md)。两者均采用四字节大端 N、种类 0x01、UTF-8 JSON 对象，LAN 上 N 为 2..32769，RFCOMM 上 N 为 2..8193（JSON 至多 8192 字节）。按长度读满，拒绝重复键、非法 UTF-8、超限、未知类型和错序帧。每条配对消息必有整数 `v:1`、字符串 `type`。以下表格列出其余必需字段。二进制、证书和时间的精确输入见[公共向量](pairing-vectors.json)。

## 字节约定与入口

- `sessionId` 是 Windows 为单个本地配对窗口生成的随机 UUID，`txId` 是 Android 为一次配对事务生成的随机 UUID；`bindingId` 是 Windows 为新绑定生成的独立随机 UUID。均用小写带连字符的非零 UUIDv4。用于密码运算时，取去掉连字符的 16 个网络顺序字节，Windows 须避免 Guid 混合端序。
- `b64u` 为 RFC 4648 URL-safe Base64，无填充、空白或非规范尾位。`pin` 是 64 个小写十六进制字符，表示 DER SubjectPublicKeyInfo 的 SHA-256；密码输入取原始 32 字节。SPKI 使用 id-ecPublicKey、namedCurve prime256v1 和 SEC1 未压缩公钥。证书有效期、用途（如有扩展）、曲线和公钥合法性逐次验证。TLS 端必须证明持有对应私钥。
- 记 `F(a,b,...)` 为逐项拼接 `uint64_le(字节数) || 原始字节`。引号中的标签和角色名均取 ASCII，无终止符。JSON 的排版与键序不参与签名或 SPAKE2 计算。
- QR 文本为 ASCII 前缀 `phonebridge:pair:v1:` 加 `b64u(UTF8(JSON))`。必需字段为 `v=1, sessionId, lanCandidates, pcPin, credential, expiresAt`。M4 可选字段仅有 `bluetoothName`，为 1..64 个 UTF-8 字节的可显示电脑蓝牙名称，不含控制字符。缺省、重名或提示过时时允许手选设备。候选为 0..8 个不同的数字 IP 端点字符串，格式为 `IPv4:port` 或 `[IPv6]:port`，十进制端口 1..65535；接收方按本地可达接口连接。该端口是配对端口。`credential` 为 CSPRNG 的 32 字节一次性秘密，`expiresAt` 为整秒 Unix UTC；窗口最长 120 秒，Windows 同时以单调计时到期，边界 `now >= expiresAt` 即失效。QR 解码上限 2048 字节。二维码只在当前窗口展示；诊断、发现广播和持久记录均排除秘密、八位码及二维码全文。
- LAN 可用时 Windows 在本地公布配对端点（DNS-SD `_pb-pair._tcp.local.`），手输也可直接指定该端点。业务发现沿用 `_phonebridge._tcp.local.`。端点、服务名及短指纹只用于定位。单机每次限一个窗口、一个模式；更换模式重新生成会话和秘密。绑定槽已占用时，两端各自取得本地换机确认并捕获旧槽代号。
- 配对专用 TLS 1.2 ECDHE+AEAD 或 TLS 1.3 要求双方发送 P-256 身份证书，完整握手、关闭会话恢复与 0-RTT。在此专用监听器，未绑定证书只取得配对资格，TLS 握手须校验证书私钥持有；业务监听器始终只接受当前已提交身份。QR 模式下 Android 在发出凭据前恒定时间比对扫描所得完整 PC pin。手输模式初始证书仅为候选，必须经下述 PAKE 确认。每一端从**本连接**的证书获得双方 pin，禁止使用对方报文字段代替本地观测。配对连接永远不接收 HELLO、通知或 ACK。

### M4 原生 RFCOMM 首次接入

Windows 打开 QR 或 MANUAL 窗口时，同时启动 LAN 配对监听和配对专用 RFCOMM 服务（SDP UUID `dd3b8a9a-1cf5-4782-985f-55f4abdb730e`）。现有业务 UUID `daf0cab0-cf17-48d4-8666-133bddfc5305` 保持仅限已提交身份。两路独立启动，一路失败仍可用另一路，均失败时报告不可用。配对服务允许系统已关联、尚无应用绑定的手机接入。Android 可在 UNBOUND 选择电脑并完成系统蓝牙关联，再打开该 UUID 的加密字节流。QR 优先经所选蓝牙设备，MANUAL 在选定电脑后只需八位码。无需 LAN 地址、mDNS 或先建业务会话。无可用蓝牙可选 LAN，身份校验失败须终止本次尝试。

两路进入同一窗口和事务处理器。先做完整双向 TLS，再执行下文同一 PAIR_OPEN、CHALLENGE、QR_PROOF 或 SPAKE2 与双向确认、PREPARE、READY、COMMIT、COMMITTED。帧字段、证明输入与日志均不变。蓝牙名称、系统配对和 SDP 仅供定位。两路竞争只消费一次秘密，共享五次错码预算、有效期及取消状态。关窗、锁窗、到期、更换模式或消费后停止该窗口的新 OPEN 并使未获胜的尝试失效，已准备事务按日志继续。无可恢复记录且无窗口时撤下配对服务。有关记录时保留或在重启后恢复仅接受匹配身份的 STATUS 查询及后续恢复帧的入口，独立于新窗口。跨路恢复重新握手，不迁移半程证明。提交后另建业务 TLS 与 HELLO。

### QR 兼容与长度

Windows 使用紧凑 JSON，完整 ASCII URI（含前缀与编码膨胀）上限 666 字节。存在 LAN 候选时默认生成旧六字段且至少保留一个真实端点，旧 Android 可照常走 LAN，新 Android 仍可手选蓝牙。无 LAN 候选且蓝牙服务已开放时保留 `lanCandidates:[]`，可附 `bluetoothName`，无需虚构地址。扩展形态供 M4 读取，严格旧读端无法用于纯蓝牙首次绑定。超长先去提示，再按可达性从末尾删候选，保留最后一个真实端点（若有），仍超限则停止展示并提示手输。Android 保留旧输入解码保护，接受旧六字段及上述扩展，空列表时引导选择蓝牙。提示不参与签名，不替代 pin 比对。原共享向量 URI 为 356 字节。`m4Qr` 提供纯蓝牙手选、含名称提示与超长需裁剪的编码样本。

## 首次证明

| 方向与 type | 其余字段 | 接收动作 |
| --- | --- | --- |
| A→B `PAIR_OPEN` | `txId, method`，method 为 `QR` 或 `MANUAL` | 仅开放的同模式窗口接受。QR 由 A 将随后收到的窗口与扫描值比对。 |
| B→A `PAIR_CHALLENGE` | `txId, method, sessionId, nonce, expiresAt` | nonce 为每次尝试独立的 32 个随机字节 b64u。B 绑定 TLS 连接、模式、事务、证书和有效期。A 校验回显和时限；QR 另校验 sessionId、expiresAt 与 QR 一致。 |
| A→B `PAIR_QR_PROOF` | `sessionId, txId, credential, clientCert, signature` | clientCert 为本连接客户端叶证书完整 DER 的 b64u。B 比对其与 TLS 叶证书一致，恒定时间校验凭据，验证该证书公钥签名。 |
| A→B `PAIR_SPAKE_A` / B→A `PAIR_SPAKE_B` | `sessionId, txId, point` | point 分别为 pA、pB 的 65 字节未压缩 SEC1 的 b64u，校验曲线方程、范围和非无穷远。 |
| A→B `PAIR_CONFIRM_A` / B→A `PAIR_CONFIRM_B` | `sessionId, txId, mac` | mac 为完整 32 字节 cA、cB 的 b64u。B 验证 cA 成功后才发送 cB；A 验证 cB 成功后才接受准备请求。 |

QR 签名输入为 `F("PhoneBridge/QR-Proof/1",sessionId,txId,nonce,androidPin,pcPin,SHA256(credentialBytes))`。签署 ECDSA-P256/SHA-256，一次哈希，签名使用严格 DER SEQUENCE(INTEGER r, INTEGER s)，再 b64u。校验两个标量均在 1..q−1。Windows 的裸 r||s 签名接口须做格式转换。认证成功时以原子操作独占该窗口并消费凭据/码，之后仅允许该事务推进。过期、已消费或跨连接重放均无绑定副作用。

**手输套件**固定为 RFC 9382 的 P-256 / SHA-256 / HKDF-SHA-256 / HMAC-SHA-256，使用 §6 P-256 的不同 M、N，h=1；A 使用 M，B 使用 N。八位码均匀随机，密码是恰好八个 ASCII 数字（含前导零）。取 `w = OS2IP(scrypt(password, salt=F("PhoneBridge/SPAKE2/w/1",sessionId), N=16384,r=8,p=1,dkLen=32)) mod q`，OS2IP 为大端，q 是曲线阶。w=0 时另开窗口。每次尝试重新均匀抽取非零临时标量 x、y。接收点和去掩码后的点均须有效且非单位元。生产端使用经验证的曲线与 PAKE 实现。[RFC 9382 §§3–6、附录 B](https://www.rfc-editor.org/rfc/rfc9382.html)

RFC 身份串分别为 `A=F("Android",androidPin)`、`B=F("Windows",pcPin)`。取 `AAD=F("PhoneBridge/SPAKE2/1",sessionId,txId,nonce,A,B)`。TT 按 RFC §3.3，由 F 编码 A、B、pA、pB、K、w；三点均用 65 字节未压缩编码，w 用固定 32 字节大端。将 SHA256(TT) 前、后 16 字节分别作为 Ke、Ka。用 Ka 作 IKM、空 salt、ASCII `ConfirmationKeys` 直接拼 AAD 作 info，用 HKDF 派生 32 字节，前后各 16 字节分别用于 HMAC(TT) 得 cA、cB。恒定时间校验，确认值只在对应连接使用。使用已确认的 TLS 证书 pin 绑定事务。完成或失败后销毁密码派生值、临时标量、TT 与各派生密钥。

B 对同一窗口串行处理尝试，跨 LAN／RFCOMM、设备、IP、连接与 txId 共用错误预算。一次错误 cA 只计一次，前四次返回 INVALID_PAIRING_CODE，第五次原子锁窗并返回 PAIRING_ATTEMPTS_EXCEEDED；重连不重置。锁窗只可由本机用户重新开窗。A 校验 cB 失败立即停止，不接受 PREPARE。限制并发与无确认连接寿命；新连接不继承上次随机数或半程证明。

## 准备、提交与恢复

Windows 是该事务的裁决方。认证成功后的四步均包含相同 `sessionId, txId, bindingId`。在稳定存储中另绑定双方完整 pin、各自本地旧槽代号和阶段。所有落盘与状态迁移串行，以旧槽代号作条件比较。事务去重使用完整元组与经认证的身份。

| 方向与 type | 转移及持久化点 |
| --- | --- |
| B→A `PAIR_PREPARE` | B 先持久化 PREPARED、预留新 bindingId，再发送。旧绑定保持可用，新身份仅可配对。 |
| A→B `PAIR_READY` | A 验证 QR 或 cB 及本地覆盖授权；先持久化双方 pin、本地定位信息（蓝牙系统设备引用或 LAN 端点）及该元组和待裁决状态，再确认。相同 PREPARE 重发同一 READY。 |
| B→A `PAIR_COMMIT` | B 收到匹配 READY 后，以一个本地事务将新绑定写为唯一活动槽并保存 COMMITTED 决定，随后发送。收到重复 READY 或已提交的恢复请求可补发。一个 txId 只能对应一次决定。 |
| A→B `PAIR_COMMITTED` | A 收到匹配 COMMIT 后原子切换并持久化决定，然后确认。重复 COMMIT 仅补确认。B 持久化对端已确认标记后允许新绑定建立业务会话。A 重新连接独立业务入口，双方重新执行 pin 校验、双向 TLS 与 HELLO。 |

本地提交时在同一串行入口封闭旧绑定及旧 epoch 的业务路由，丢弃旧回调、票据、重试队列、去重记录、活卡与 RAM 历史，释放旧句柄。拒绝旧代号／旧连接上的迟到帧。Android 发起新 senderEpoch，Windows 分配新 receiverEpoch；只有各自在本地提交相同新绑定后才可开通新业务。提交前候选身份不得投递；两端的本地提交点可错开。换机和解绑后的陈旧恢复消息不得复活旧槽。

**恢复连接。** 有可查询的事务决定或未清事务时，允许通过任一可用配对入口重连，即使首次窗口已关闭。双方以事务日志中的新证书 pin 做完整双向 TLS；若共用监听器，服务端在处理请求时按实时 TLS 身份和元组精确选择日志。A 的第一帧为 `PAIR_STATUS(sessionId,txId,bindingId)`。B 回复 `PAIR_STATE(sessionId,txId,bindingId,state)`，state 仅取 PREPARED、COMMITTED、ABORTED。匹配 PREPARED 时 B 重发 PREPARE、A 重发 READY；匹配 COMMITTED 时 B 重发 COMMIT，A 幂等补确认。ABORTED 仅释放候选，保留原绑定。身份或元组不匹配及未知事务统一拒绝，不泄露状态。仅获知 txId 无权查询。

PC 可在收到 READY 以前取消或在准备租约到期（准备落盘后 120 秒）持久化 ABORTED，原子裁决与接收 READY 互斥。已落盘的 COMMITTED 不因超时或缺确认回滚。A 发过 READY 后遇到断连／重启保留日志并查询，不自行推断失败。配对窗口期限仅控制首次证明；事务决定和查询不沿用该期限。双方在自己可能需重发的期间保存决定与 pin：B 至少保留到双方确认且新绑定被明确替换／解绑，A 在该绑定存续期间可重复确认；ABORTED 记录供已暂存方查询，清理仅在已知对端已放弃或显式本地重置时进行。若首次证明或首个 PREPARE 尚未被 A 验证并暂存就中断，A 重新申请窗口，B 的旧准备可到期取消。恢复连接只开放上述事务动作，禁止据此授予业务。

**错误帧。** `PAIR_ERROR` 包含 `v,type,txId,code`，已知窗口时附 `sessionId`，错码／锁窗附整数 `remainingManualAttempts`（4..0）。返回后关闭尝试连接。窗过期为 PAIR_WINDOW_EXPIRED，模式或事务错序／重放、凭据或证明无效为 PAIR_REJECTED，格式非法为 INVALID_FRAME，主版本不合为 PROTOCOL_VERSION_INCOMPATIBLE（回复本端 v=1）。失去网络按本地 LINK_UNAVAILABLE 处理。并发占用时关闭新增尝试，保持已建立尝试。消息仅按当前阶段、对端和方向接收；比较时字段冲突即拒绝，不能用新字段覆盖日志。M0 对端缺少配对端点时显示不支持或不可达，禁止退回明文绑定。

**生命周期细节。** 首次窗口及挑战仅在 RAM 内；重启关闭窗口，重开需要用户操作。每个槽同时至多保留一个未裁决候选；不同 txId 或不同 pin 不得接管它。A 发过 READY 后的取消只能结束前台等待，直至查询到持久决定才可丢弃候选。A 本地已提交而 COMMITTED 确认可能丢失时，在业务连接被拒或进程恢复后也执行 STATUS 流程。B 于同一活动绑定收到重复 COMMITTED 幂等成功。出错时若连有效 txId 都无法解析则直接关闭。TLS 失败也在读写配对帧之前关闭。

**向量使用。** `frames` 每个条目是一个完整载荷。场景 steps 按方向表顺序引用它们，drop 表示发送方已执行、接收方没收到。每个场景以自己的初始槽位和时钟运行，重启只带回已持久化的槽与事务决定。认证流程的定时样本使用固定的测试 UTC 时间。`manualAttempts.input` 中密码、x/y 与 nonce 全为公开测试输入；不同码的场景用各自的 w 计算。六个 `frameHex` 给出紧凑 JSON 样本的完整前缀、种类和载荷字节，可直接喂给分帧器。接收方仍须允许合法的其他 JSON 键序。
