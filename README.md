# GameServer-Kcp

[MobaLockStep](https://github.com/HappyCode001/MobaLockStep) 的帧同步服务端：.NET 10 控制台程序，UDP 承载 KCP 会话，负责输入汇聚与逻辑帧广播。

## 依赖

| 包 | 版本 |
|---|---|
| Kcp | 2.7.0 |
| Google.Protobuf | 3.35.1 |
| DotNetty.Transport | 0.7.6（已引入，当前未使用） |

## 目录

| 路径 | 职责 |
|---|---|
| `GameServer-Kcp/Program.cs` | 入口：`timeBeginPeriod(1)`、`KcpServer.Start(9000)`、按 Q 退出 |
| `GameServer-Kcp/KcpServer.cs` | 会话表、握手、2 人开房、输入广播、空闲清理 |
| `GameServer-Kcp/GamePlay.cs` | 15Hz 逻辑帧步进、输入队列、追帧重放 |
| `GameServer-Kcp/ResolvePackage.cs` | 上行包解析（`mesType` 分发） |
| `GameServer-Kcp/Log.cs` | 带状态色标记的日志（`Log.Tag(LogTag, msg)`） |
| `GameServer-Kcp/Protobuff/HeroPosition.cs` | protobuf 生成代码 |
| `start-server.bat` | 双击启动：编译 → 复制到 `%TEMP%\gs-run` → 当前窗口运行 |
| `run-server.ps1` | 同上的 PowerShell 版，`-Stop` 只停本脚本起的实例 |

## 运行

```bat
start-server.bat
```

或：

```powershell
powershell -ExecutionPolicy Bypass -File .\run-server.ps1
powershell -ExecutionPolicy Bypass -File .\run-server.ps1 -Stop   :: 停止
```

- 默认端口 **UDP 9000**；关掉窗口或按 `Q` 即停。
- **为什么要复制到 `%TEMP%\gs-run` 再跑**：直接在仓库 `bin\` 里运行会锁住 `GameServer-Kcp.dll`，之后 `dotnet build` / VS 编译会报「文件被 .NET Host 锁定，超出重试计数」。
- `start-server.bat` 与 `run-server.ps1` 里硬编码了仓库路径 `C:\Users\30695\source\repos\GameServer-Kcp`，换机器需要改。

## 行为要点

- **conv 不硬编码**：服务端取客户端首个 UDP 数据报的前 4 字节作为该会话的 conv，`PlayerID` 即 conv 字符串。
- **2 人开房**：两名玩家握手到齐后创建房间并开始 15Hz 逻辑帧步进，之后广播所有上行输入。
- **房间常驻**：在线数归零即结束本局、回到等待状态，**进程不需要重启**；空闲会话 5s 清理。
- **日志状态色**：连接 / 握手 / 房间 / 开局 / 追帧 / 同步 / 帧 / 断线 / 配置 / 错误，控制台按状态映射 16 色输出。
- 时钟精度：`timeBeginPeriod(1)` + 2ms 轮询，避免默认 15.625ms 定时器粒度。

## 不入库

`bin/`、`obj/`、`.vs/`、`*.user`。
