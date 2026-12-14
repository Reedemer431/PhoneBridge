# Wi-Fi Direct 专属直连 · wire 1.2

协商能力为 `WIFI_DIRECT_BOOTSTRAP`。双方仅在支持本扩展的已绑定 RFCOMM 业务路径 HELLO／ACK 中声明并取交集。minor ≥ 2、双方 pin 已核验、当前绑定和 pathId 仍有效才可收发下表 0x01 帧；沿用 RFCOMM 8192 字节 JSON 上限、重复键拒绝和通知优先规则。缺少能力或老版本时不发送新消息，沿用原 5 MiB 限制与 LAN 等待。直连就绪后控制与数据仍使用既有 LAN_TRANSFER 1.1，不增加业务身份或文件协议。

每帧公共字段为 v=1、type、bindingId、senderEpoch、receiverEpoch、requestId。epoch 按本帧实际方向填写；requestId 是每次协商新生成的非零小写 UUID。所有帧仅限本次 RFCOMM 路径和代际，禁止跨绑定／旧路径重放。下表字段均为顶层必填，字段集封闭。

| type | 方向和额外字段 | 语义 |
| --- | --- | --- |
| DIRECT_REQUEST | Android → Windows；reason 为 LARGE_BATCH、PAUSED_BATCH 或 USER | 申请建链。Windows 本机触发时可直接发 DIRECT_OFFER。 |
| DIRECT_OFFER | Windows → Android；ssid、passphrase、candidates、ttlSeconds | 当前绑定的一次性入网邀请。ssid 为 DIRECT-PB- 加 12 个随机小写十六进制字符；密码取密码学随机 24 字节的无填充 base64url（32 字符）。candidates 为 1..4 个互异的 {ip,port}，ip 为本次 GO 接口的 IPv4 单播字面量，port 为整数 1..65535。ttlSeconds 固定 120。 |
| DIRECT_END | 双向；code 为下列终止原因之一 | 结束对应协商或活动会话，停止使用该代凭据并释放资源；不回送 END。 |

终止原因：CLOSED（手动／正常结束）、IDLE、EXPIRED、BUSY、NO_ADAPTER、WIFI_OFF、LEGACY_UNSUPPORTED、JOIN_DECLINED、JOIN_UNAVAILABLE、PERMISSION_REQUIRED、AUTH_FAILED、LINK_LOST。消息不含平台自由文本。Windows 为单次绑定只持有一个活动 ID。重复请求不重新生成凭据、不延长期限；重复邀请不触发二次系统请求。不同 ID 并发时 Windows 保留已有 ID，对新请求回 BUSY；Android 接受 Windows 当前邀请，迟到的其他 ID 终止帧不得关闭已选会话。当期已结束 ID 在当前控制路径内不得复用。

发端从发布时起、收端从首次收到邀请时起按单调时钟限时，发端截止是最终上限。只有通过邀请对应 GO 接口上的双向 TLS、绑定 pin、HELLO 与 LAN_TRANSFER 才结束入网计时。未经认证的客户端不得消费邀请、获得文件或延长时限。成功后拒绝新入网会话，GO 在活动会话期间保持可用；数据连接继续使用原单次 DATA_OPEN 授权。禁止将 Wi-Fi 密码作为业务身份。物理关联或取得 IP 均不能标记 READY。候选必须属于本次 Network 的直连前缀且由 GO 实际持有；拒绝默认路由、组播、回环、广播、未指定地址和其他接口。控制连接和所有数据连接使用同一指定接口／Network。

超限批次优先已就绪常规 LAN。直连 READY 仅增加高速传输路径，RFCOMM 保持常驻，继续优先承载通知、OTP 和限内新批次。仅蓝牙时按整批触发；未知流在额度加一字节处停止蓝牙预检，保留可重开源或已读前缀以便高速发送，不能恢复源时要求重选。直连失败或用户拒绝时保留暂停状态，禁止自动反复弹窗。已暂停批次沿用 batchId、transferId，经 QUERY、前缀校验、ACCEPT 和新数据授权续传；蓝牙不发送超限批次前缀。丢直连时按同一检查点语义退回常规 LAN／蓝牙。

在途传输、排队待提交或回执恢复期间不计空闲；就绪且无业务连续 60 秒由 Windows 终止，心跳不续期。OPEN 后的 RFCOMM 控制路径丢失按 LINK_LOST 结束该代直连。关闭、建链失败、空闲、换绑／解绑或进程退出时双方独立执行幂等清理，无需等待对端：停止广播，关闭连接和监听器，注销 NetworkCallback，释放 Network 请求，清除内存中 SSID／密码和候选。凭据禁止持久化、日志、诊断转储、剪贴板或 UI 历史。静态向量仅含公开合成数据。[测试向量](direct-vectors.json) · [静态校验](check-direct.py)
