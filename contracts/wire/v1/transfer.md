# 文件与剪贴板 · wire 1.1

控制帧沿用 [v1 封装、长度和调度](README.md)。每条已绑定 mTLS 控制路径独立取 minor 的较小值及能力交集。通知要求 NOTIFICATION_ACK；传输要求 minor ≥ 1，并在 LAN 回显 LAN_TRANSFER，或在 RFCOMM 回显 RFCOMM_SMALL_TRANSFER。minor 0、缺失能力或换路未完成 HELLO 时禁止发 OFFER／数据。两端均可发起业务操作。M4 双路就绪按整批选路，限内优先 RFCOMM，超限优先常规 LAN 或按需直连。每批控制与数据使用该批选定路径，通知主通道独立。

## 共同字段

每帧必含 v=1、type、bindingId（1..128 UTF-8 字节）、senderEpoch、receiverEpoch、batchId、transferId。四个 ID（两个 epoch、批、条目）均为非零小写带连字符 UUID。epoch 按本帧的实际发送与接收方向填写，回复时交换。整批 REJECT／CANCEL 可省略 transferId。pathId 是本地已认证路径代号。处理前复核当前绑定、路径代际、epoch、能力、批与条目状态。字节数及偏移为精确 JSON u64，运算检查溢出；哈希和 token 均为 64 个小写十六进制字符。字段无值的规则见 v1；下表可选项标 ?。

| type | 专有字段 | 方向与判定 |
| --- | --- | --- |
| OFFER | itemIndex、itemCount（u32，0 ≤ index < count），kind、displayName?、mimeType、totalBytes、batchTotalBytes、seekable（布尔）、restart?（布尔，默认 false） | 源→收。FILE 必带 1..255 UTF-8 字节展示名，MIME 为小写 type/subtype（总长 ≤127，token 字符为小写字母、数字及 ASCII 标点 0x21、23、24、25、26、27、2B、2D、2E、5E、5F、60、7C、7E（十六进制））。接收端将展示名限制为单个安全文件名。同批所有声明一致，已知条目长度不得超过已知批长。两项大小可未知（null 或缺省）；未知条目不得声明已知批长，单项已知时两者若同时提供须相等。RFCOMM 必须同时给出准确长度并在 ACCEPT 前核齐全批。 |
| ACCEPT | offset、prefixSha256? | 收→源。offset 是下一待写位置；为零时省略摘要，非零时必带已持久化前缀摘要。重复 OFFER 校验同一元数据。 |
| REJECT | body={code,retryable} | 收→源。拒绝条目或整批，终止相应排队及授权。code 为 1..64 位大写 ASCII 字母、数字或下划线；retryable 为布尔。 |
| DATA_GRANT | port（1..65535）、token、ttlSeconds（1..30） | 仅 Windows→Android，在 LAN 控制流上对已接受条目签发，不论内容方向。 |
| DATA_OPEN / DATA_OPEN_OK | OPEN 带 token；OK 无专有字段 | Android→Windows / Windows→Android。均为独立 LAN 数据流上的 0x01 首轮帧，JSON 上限 32768 字节；其余传输控制消息走控制路径。 |
| PROGRESS | offset | 收→源，已写入的下一位置，须单调且不超过已发范围；不代表持久化检查点。 |
| FINISH | sizeBytes、sha256 | 源→收。零长也发送；按实际字节与整项摘要验收，跨连接到达次序不保证，须等待该项全部已写。 |
| COMMITTED | sizeBytes、sha256 | 收→源。实际发布或核实原提交后回执，发端匹配 FINISH 方可显示成功。 |
| CANCEL | body（同 REJECT） | 双向，条目或整批；收端串行裁决，已提交项重放 COMMITTED。 |
| TRANSFER_QUERY | 无 | 源→收，重连握手后按原批、条目和绑定查询文件。epoch 使用新连接上下文。 |
| TRANSFER_STATUS | status、body? | 收→源，UNKNOWN／PENDING／CANCELED／FAILED。仅 FAILED 必带错误 body。已提交直接回 COMMITTED。 |

有效绑定的唯一对端自动收件。两方向各允许一个活跃数据流，其他条目排队。剪贴板 OFFER 使用 kind=CLIPBOARD、itemCount=1、itemIndex=0、seekable=false、restart=false 或省略、无展示名；totalBytes 为正，mimeType 仅 text/plain;charset=utf-8 或 image/png。文本保持原字符，图片以限像素后最终编码的 PNG 计量。元数据不携带内容或本机 URI。收件写剪贴板（或提供本机复制），避免回传；不持久化剪贴板回执、源或检查点。

## 独立数据流

Windows 以安全随机源生成 32 字节令牌，内存登记绑定、当前控制 pathId、两端 epoch、内容方向、batchId、transferId 和单调时钟截止点。Android 连接同一已认证 Windows 主机的 grant 端口，再次完成绑定身份的双向 TLS，发送 DATA_OPEN。Windows 串行核验全部作用域、截止点及 token 并一次消费，再回 DATA_OPEN_OK；两端核对 OK 后仅允许获准方向和条目的 0x02（以及双方控制路径已协商 `LAN_PAUSE_V1` 时的 0x03 零载荷暂停保活帧：`N=25`，携带当前 16 字节 `transferId` 与 8 字节当前 `offset`，发送端暂停期间周期发送以维持数据连接读超时不断连，未协商时收到 0x03 按 `INVALID_FRAME` 拒收）。重放、错域或过期关闭数据连接。每方向最多一个在用或待用授权；取消、完成、换路径、断线、解绑均撤销有关授权和数据流。重新连接须重新签发。令牌不进日志。

## 检查点与提交恢复

1. 断线冻结文件条目。若仅剩蓝牙，按原批已证实的总长及能力重检，超额或未知保持暂停，原批蓝牙数据为零。其他新小批可独立发送。
2. 文件重连先 QUERY。PENDING 时重发原 OFFER，由收端恢复已落盘检查点，截掉未同步尾部、验证前缀后 ACCEPT。UNKNOWN 可从零以原 ID 重新 OFFER。CANCELED／FAILED 交付终态。收到 COMMITTED 核对大小和摘要后结束。
3. 发端以本地保存的源标识、授权和前缀验证非零 offset。不可定位但可重开时重新 OFFER(restart=true)，收端仅对未提交对象清空检查点并 ACCEPT(0)。变化的源以 SOURCE_CHANGED 结束并由用户重新发起；失权报 SOURCE_RESELECT_REQUIRED。重启不可复用旧剪贴板操作。
4. 接收端在校验后持久化发布意图、预留目标与摘要，再原子发布，持久化回执，最后回 COMMITTED。查询优先恢复未决意图，按原目标核实大小与哈希，只允许同一条目产生一份对象。取消先到则清理未发布对象，发布成功优先回原回执。过期或失败回收暂存。回执只传大小与哈希；本地对象引用留在宿主。

[传输帧样例](transfer-vectors.json) · [蓝牙共享向量](transfer-boundaries.json) · [静态校验](check-transfer.py)
