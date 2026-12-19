# 本机双开和回环网络测试

这套工具面向 Windows 版 shapez 2。请使用自己安装的游戏和模组，只在本机运行。正常联机和安装发布包都不需要这里的测试辅助模组。

## 已准备好环境时

| 入口 | 操作 |
| --- | --- |
| `Start-LocalPair.cmd` | 启动两个窗口，房主载入准备时复制的原始测试存档，客户端自动直连。 |
| `Delay-20ms.cmd` | 自动联机，施加 20 ms 额外往返延迟和每个 UDP 数据报 0.1% 的独立随机丢弃概率。适合试用低延迟下的流畅模式。 |
| `Manual.cmd` | 停在主菜单。房主选择测试存档或新游戏，进入后按 Esc 选择“开启联机”。客户端从“多人联机”点击“直接连接”。 |
| `Delay-150ms.cmd` | 自动联机，施加 150 ms 额外往返延迟和每个 UDP 数据报 1% 的独立随机丢弃概率。 |

自动模式每次从同一份 `input.spz2` 开始，游戏产生的新存档保存在房主测试目录。要继续上次测试进度，请用手动模式。关闭两个窗口后再开始下一轮。首次启动需等两边都完成预加载。两个窗口各自设为 1280×720，启动时静音。按 Alt+Tab 切换操作。

在暂停菜单切换 **传输模式**，在 **网络 · 精简** 按钮切换详情。详情显示当前连接实际采用的模式。任一端要求稳定优先，这一条连接就按稳定优先运行。两端都选流畅优先即可恢复。切换不会重新加载房间。

对比体验时，建议先运行 `Delay-20ms.cmd`，让房主和客户端看同一段传送带。用客户端连续拆放一段，观察本地显示、房主画面与待确认数。保持房主为流畅优先，在客户端切换稳定优先，再切回来。等待确认数归零后检查两边的方向和位置。退出两个窗口后用 `Delay-150ms.cmd` 重复操作。所有入口都支持在命令行追加 `-CheckOnly` 检查环境和端口。

要测试其他网络条件，可从仓库根目录运行以下命令。

```powershell
.\tmp\test\LocalPair\Start-LocalPair.ps1 -RttMs 200 -LossPermille 10
.\tmp\test\LocalPair\Start-LocalPair.ps1 -Manual -RttMs 30 -LossPermille 5
.\tmp\test\LocalPair\Start-LocalPair.ps1 -CheckOnly
```

- `RttMs` 接受 0–500 的偶数。每个方向增加其一半的延迟，游戏和帧调度还会带来额外等待。`LossPermille` 范围 0–50，10 代表 1%。每次实际丢包数会浮动。
- 默认本机直连 UDP 7777。启用模拟后，客户端测试辅助模组在本机 7778 端口延迟并转发数据到 7777。模拟覆盖存档传输和游戏内操作。退出即停止，不修改系统网络设置。
- 仅在两份测试副本中使用游戏的 `--disable-store-sdk` 和模组的 `--mp-loopback`。Steam 好友、创意工坊联机、房间邀请和外网中继不在该测试范围内。
- 日志位于 `tmp/test/smooth/sessions/<本次编号>/Host.log` 和 `Client.log`。模拟器的统计包含入场存档、双向 ENet 数据和被丢弃的 UDP 载荷。HUD 的丢包率由收到的探测序号估算。两者统计口径不同。
- 双开共享 GPU、CPU 和内存。建议先按相同帧率比较，尤其关注连续铺设、同格冲突、方向、逻辑和液体。关闭游戏前确认测试存档保存在房主副本中。

## 从源码首次准备

需要 Windows、PowerShell 7、.NET SDK、可创建符号链接的权限、游戏 1.3.0-rc1 和已下载的模组依赖。准备脚本从游戏库的 `steamapps/workshop/content/2162800` 读取依赖。其他位置可用 `-WorkshopDirectory` 指定。先按仓库 README 构建模组。关闭已有游戏，在仓库根目录指定本机路径。

```powershell
$game = 'D:\SteamLibrary\steamapps\common\shapez 2'
$mod = '.\bin\Release\1.3.1\Shapez2Multiplayer'
$save = 'D:\MyTestSaves\factory.spz2'
.\tmp\test\LocalPair\Prepare-LocalPair.ps1 -GameDirectory $game -ModDirectory $mod -InputSave $save
```

不指定 `-InputSave` 时只使用手动入口。第一次启动先用手动模式完成两个窗口可能出现的游戏提示，然后退出。准备脚本遇到已有测试目录会停止，避免覆盖已有测试存档。

## 隔离范围

- `tmp/test/smooth/twins/{Host,Client}` 保存游戏可执行文件和 Managed 程序集的私有副本。每个副本有独立的 `boot.config`、`app.info`。仅从副本移除单实例标记，并用依赖中已有的 Mono.Cecil 将副本里的游戏数据、偏好和成就目录指向各自的测试目录。脚本要求指定版本的路径调用位置和数量。
- 大型资源和运行库通过符号链接引用原安装，**不要在测试目录修改链接指向的文件**。游戏更新后先检查版本并重新准备副本。安装目录、Workshop 目录和正式存档不会被写入。
- `tmp/test/smooth/profiles/{Host,Client}` 各自包含模组、设置与测试存档。在 `%USERPROFILE%\AppData\LocalLow\Shapez2Multiplayer Lab` 建立指向 `profiles` 的目录联接。不要移动已准备好的工作区，副本使用绝对路径。清理环境时先关闭双端，确认目录联接目标后仅移除该联接，保留需要的存档。
- 只复制测试所需的本地依赖并调整副本的依赖 ID。游戏文件、Workshop 文件、私有存档、运行日志均不随仓库和发布包分发。
- 隔离范围包括游戏存档、蓝图、游戏设置和模组目录。Unity 原生分析和着色器统计仍可能读写正式配置下的 `Unity/<项目编号>/Analytics` 或 `Unity/ShaderVariantAnalytics` 缓存。测试工具不会移动、删除或重定向这些正式目录。
