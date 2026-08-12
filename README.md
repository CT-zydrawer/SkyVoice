# SkyVoice — Simple Voice Chat 独立语音客户端

不开 Minecraft，仅凭「服务器 IP + Token + 玩家 UUID」加入已部署
[Simple Voice Chat](https://github.com/henkelmax/simple-voice-chat)（Bukkit 2.5.26-lite2）的语音会话。

## 功能

- ✅ 控制面：HTTP-API v2（Bearer Token）——`/secret` 取连接参数与 Secret，统一 `{"ok":true}` 响应
- ✅ 群组管理：HTTP 建群/加群/退群/群列表/成员查询（中文群名自动编码），连接时可自动加入指定群
- ✅ 昵称与说话者姓名：加群/建群上报昵称，连接时同步群成员，说话列表显示昵称而非 UUID
- ✅ 主动断开：断开/关窗时调用 `/disconnect` 清理服务端连接与状态（Secret 保留）
- ✅ 数据面：UDP 24454，协议 compat 18，与官方逐字节兼容
- ✅ 认证状态机：Authenticate → ConnectionCheck → KeepAlive 心跳 + 超时检测
- ✅ 断线自动重连（指数退避，Secret 复用）
- ✅ 麦克风预处理：RNNoise 降噪（4 档强度：关/弱/中/强，干湿混合）+ 手动输入增益（-12~+24dB）+
  AGC（自动增益，叠加在手动增益之上）+ 双门控 VAD（音量阈值 AND 语音概率 ≥ 0.95）
- ✅ 播放：Opus 解码 + 自适应抖动缓冲（40~160ms 按网络状况动态调整）+ 等音量立体声混音
  （多人同说能量归一化防削波）+ 每个说话人独立音量（0~200%，持久化）
- ✅ 说话人指示、麦克风 VU 表、日志面板、静音/PTT/耳语；PTT 支持空格键（焦点在输入框时不误触）
- ✅ 内置网页版（Web 桥，与 3-web-bridge v2 核心功能对齐）：群列表/加群/退群/建群/删群/成员、在线玩家、
  服务器状态（含 serverClosing）、多服务器配置、自动重连、设备选择/降噪/回声消除
- ❌ 玩家在线列表 / 空间音频（受限于无 MC 插件通道，详见设计文档）

## 运行

```bash
dotnet run --project SkyVoice
```

首次启动后在「连接设置」填入：

| 项 | 说明 |
|---|---|
| 服务器地址 | 例如 `14.103.217.95` |
| HTTP 端口 | 服务端 `http_port`（默认 28888） |
| Token | 服务端 `http_token` |
| 玩家名 / UUID | 留空 UUID 时按离线规则由玩家名生成（与服务端 offline UUID 一致） |
| 麦克风 / 扬声器 | 自动枚举系统设备 |

在「连接设置」还可配置连接时自动加入的群（群名/密码/类型）。回「启动连接」页点「连接」，
会自动完成「取 Secret → 加入群 → UDP 认证」；群组面板可刷新群列表、加入/创建/退出群。
日志出现 `连接成功 (ConnectionCheckAck)` 即进入语音。

## 内置网页版（Web 桥）

「设置」页点「开启网页桥」后，本机即同时提供两个服务（与 3-web-bridge v2 协议一致）：

| 服务 | 端口 | 说明 |
|---|---|---|
| HTTP 页面 | 28890 | `http://localhost:28890/` 网页版客户端；`/api.html` API 调试台 |
| WebSocket 语音桥 | 28889 | 浏览器 ↔ 桥 ↔ UDP 语音（每个连接独立会话） |

网页版功能（与 Java 版 3-web-bridge v2 对齐）：

- 连接：服务器 IP / HTTP 端口 / Token / UUID / 昵称，多服务器配置保存（localStorage），断线自动重连（指数退避）
- 语音：VAD 自动 / PTT 按住说话（鼠标/触摸/空格），静音，灵敏度调节，麦克风/扬声器选择，降噪与回声消除开关
- 群组：群列表刷新、加群（密码提示）、建群（普通/公开/隔离）、退群、删群、成员列表（30 秒自动刷新）
- 服务器：在线玩家列表、状态面板（插件版本/在线数/群数/运行时长/密钥数，`serverClosing` 时红色告警）
- 说话者指示：头像 + 昵称（本地彩色首字母，mc-heads.net 增强）
- 音频下行经桥降采样 48k→24k 发送（带宽减半，语音无感知损失）；上行保持 48k 全帧

`/api` 为同源反向代理（服务端无需开放 CORS）：网页通过它调用 `/players /status` 等
HTTP-API 端点；path 校验（必须 `/` 开头且不含 `..`）、POST body 上限 64KB、失败不回显内部细节。

> 注：本版为精简核心版（仅 HTTP-API 10 个端点，不含 /chat /broadcast /console）；
> 带 /chat /broadcast /console 的全量版见 `SkyVoice-Full/`。

注意：桥绑定 `0.0.0.0`，局域网内其他设备也可打开 `http://<本机IP>:28890/`；Token 明文经 HTTP/WS
传输，请仅在可信网络使用。

## 架构

```
Views (Avalonia) ──▶ Core.VoiceChatClient（门面：连接编排 + 重连）
                        ├─ Core.Net.HttpSecretClient   HTTP-API v2（Secret + 群组 + 昵称 + /disconnect）
                        ├─ Core.Net.VoiceChatConnection UDP 认证/心跳状态机
                        └─ Core.Audio.AudioPipeline    采集→降噪/AGC→VAD→Opus→发送
                                                      接收→抖动缓冲→混音→播放
                        Core.Protocol.*                 报文序列化/AES（与 2.5.26 一致）
```

协议要点（详见 `Core/Protocol`）：

- 帧格式：`0xFF` + 客户端→服务端附加 16B 玩家 UUID + VarInt(密文长度) + AES 密文
- 加密：AES/CBC/PKCS5Padding，密钥 = Secret UUID 的 16 字节大端原始值，16B 随机 IV 前置
- 包类型：0x01 Mic / 0x02 PlayerSound / 0x03 GroupSound / 0x04 LocationSound /
  0x05 Authenticate / 0x06 Ack / 0x07 Ping / 0x08 KeepAlive / 0x09 ConnectionCheck / 0x0A Ack

## 兼容性验证（2026-08-10）

- 以 `voicechat-bukkit-2.5.26.jar` 字节码为基准核对全部 10 个包字段顺序
- 与参考 Java 实现做双向报文互解析：Java 生成 → C# 解析 ✓，C# 生成 → Java 解析 ✓
  （覆盖认证包、Ping、KeepAlive，含 AES 加解密）
- 真实 UDP 联调：C# 客户端 ↔ Java 参考服务端，完整跑通
  AuthenticateAck → ConnectionCheckAck → Connected ✓
- HTTP-API v2 客户端对照 mock 服务端（文档响应格式）13 项断言全部通过：
  覆盖 /secret、群组端点、401/400 错误解析与中文群名编码

## 配置

配置文件位于 `%APPDATA%\SkyVoice\config.json`。按设计文档约定：
Secret 只存内存、不落盘；每次连接重新经 HTTP 获取（服务端按玩家 UUID 复用同一 Secret）。

## 依赖

- NAudio 2.3.0（采集/播放）
- OpusDotNet 1.0.3 + libopus（Opus 编解码）
- YellowDogMan.RRNoise.NET 0.1.6（RNNoise 降噪，原生库随包分发）
- Avalonia 12（UI）
