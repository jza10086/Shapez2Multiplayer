# Shapez2Multiplayer · Community fork

**Experimental mod 1.3.0 for [shapez 2](https://store.steampowered.com/app/2162800/) 1.3.x.** Everyone must run the same build and game content. Protocol 4 requires 1.3.0 on every peer. Keep a copy of [1.2.1](https://github.com/jza10086/Shapez2Multiplayer/tree/8f03c5f3d31c07a9316d74887cc0e3dccc7c3f03) outside the mods directory for rollback. Back up the host save before testing.

This GitHub fork starts from [Bknibb's 1.1.9](https://github.com/Bknibb/Shapez2Multiplayer/commit/5ab336eb31018eefbc2cfbae90e6229f455c9e96). The networking changes draw on [ShaneYu's network improvements](https://github.com/ShaneYu/Shapez2Multiplayer/commit/8e1dce2727c4a175b3a3a199b1e40c553b36e35d), including per-peer retries, player IDs and camera jumps. This fork added host-authoritative synchronization on 2026-12-17 and client prediction on 2026-12-18. Version 1.3.0 adds network telemetry and periodic reconciliation of running factory equipment.

## 使用说明

这是面向游戏 1.3 系列的实验版。所有人都要停用原版联机模组，安装相同版本的本分支和依赖。请先备份房主存档。新玩家加入和重新同步时，游戏会暂停并触发房主的正常存档流程。建议只和可信任的朋友测试。

- Windows 下把安装包中的 `Shapez2Multiplayer` 文件夹放进 `%USERPROFILE%\AppData\LocalLow\tobspr Games\shapez 2\mods\`，确认文件夹内直接包含 `manifest.json`。启用下方列出的依赖和联机模组，重启游戏。本版使用协议 4，房主与客户端要一起更新。想保留 1.2.1 时，将旧版文件夹移到 `mods` 目录外。回退时所有人一起换回旧版。
- 房主在暂停菜单点击 **HOST**。客户端可以用 Steam 邀请、好友列表或 **DIRECT CONNECT** 加入。**GO TO** 可以把镜头移到其他玩家的光标处。
- 普通建筑和传送带的放置、拆除、替换会先在本地显示。房主确认后才计入撤销记录。同一格发生冲突时，客户端会撤回受影响的预测，采用房主的结果，再重试仍有效的本地操作。
- 收费蓝图、平台、研究、撤销、重做和超出预测上限的修改要等房主确认。传输大蓝图时仍可继续普通铺设。为保持执行顺序，后续操作的最终确认可能延迟数秒。
- 发现地图差异时，客户端会尝试重新加入并获取房主存档。也可以在暂停菜单点击 **RELOAD HOST SAVE**。两次恢复至少间隔 120 秒，等待建筑操作确认期间按钮暂不可用。重新加入会清空该客户端的撤销历史。
- 已在本地 1.3.0-rc1 程序集上构建并运行离线测试。请用存档副本验证双机联机、Steam 邀请、界面布局及大型工厂长期运行效果。

### 网络面板与工厂校正

联机时右上角默认显示延迟和入站探测丢包率。在暂停菜单点击 **网络 · 精简** 或 **NET · SMALL**，依次切换到详情、关闭和精简。暂停菜单的玩家列表也显示网络质量。面板开关只影响显示。

| 指标 | 如何理解 |
| --- | --- |
| 延迟、丢包、抖动 | 延迟取自 ENet 或 Steam 的往返时间。每约 100 ms 发送一次不可靠探测包，最多统计最近 200 个样本，留出 4 个序号等待迟到包。有效样本少于 20 个或连续 2 秒没收到探测时，丢包显示 `--`。抖动按发送和到达间隔的偏差平滑计算。 |
| 上行、下行、仿真积压 | 流量统计模组收发的数据帧，不含底层协议开销。积压按双方最近报告的游戏模拟时刻估算，会受网络传输、暂停和模拟速度影响。房主显示各连接最差值及合计流量。 |
| 待确认、回滚、校正 | 客户端等待房主确认的操作数、重新处理本地预测的次数，以及实际修复的状态组数。 |
| 状态组、跳过、上次 | 房主显示累计发送的状态组数，客户端显示已检查的状态组数。跳过可能来自拓扑变化、待确认的本地编辑、时刻不符或大小限制。上次表示距离最近一次处理状态包的时间。 |

房主约每 1.2 秒尝试一次分批检查。优先检查近期编辑附近的设备，再轮流检查其余区域。覆盖普通传送带路径、逻辑线网与动态无线频道、管道和相连的储液容器，以及部分机器内部状态。校正可能让物品位置或液量发生跳变。大工厂需要多轮才能覆盖，超限区段、列车、太空运输和未知模组设备没有完整保障。

## Build on Windows

Use the .NET 10 SDK, an installed copy of shapez 2 and the following mod dependencies. Adjust the Steam library path to match your installation.

- [HarmonyX](https://steamcommunity.com/sharedfiles/filedetails/?id=3720742050) and its dependencies
- [Steamworks Platform Resolver](https://steamcommunity.com/sharedfiles/filedetails/?id=3720740565)
- [Shapez2UILib](https://steamcommunity.com/sharedfiles/filedetails/?id=3735218203)

```powershell
$library = Join-Path ${env:ProgramFiles(x86)} 'Steam\steamapps'
$mods = Join-Path $library 'workshop\content\2162800'
$env:SPZ2_PATH = Join-Path $library 'common\shapez 2\shapez 2_Data\Managed'
$env:SPZ2_UILIB = Join-Path $mods '3735218203\Shapez2UILib.dll'
dotnet build Shapez2Multiplayer.csproj -c Release
```

Copy the **Shapez2Multiplayer** folder from `bin/Release/1.3.0/` into the game's local mods directory. Keep `manifest.json` directly inside this folder. Enable the dependencies and this fork, then restart the game. Disable the original Workshop item `3723300107` on all peers. A local UI library build can override the default mod ID using `-p:UiLibModId=<id>`. Building this project does not install or upload anything to Steam.

## Play

Select **HOST** in the pause menu. Friends can join through Steam or use **DIRECT CONNECT** with the host's IP address on UDP port 7777. Use a trusted network. Direct connections have no password or account verification. The host owns the save and triggers a save when a player joins.

**GO TO** moves the camera to another player's cursor. **RELOAD HOST SAVE** returns a client to the menu and reconnects to receive a fresh snapshot. Recovery resets that client's undo history. There is a two-minute cooldown to prevent repeated reloads.

The top-right HUD starts in compact mode. Select **NET · SMALL** in the pause menu to cycle through detailed and hidden modes. The panel refreshes four times a second. RTT comes from the transport. Loss estimates missing inbound probes at about 10 Hz with a 200-sample window, a four-sequence grace period and a 20-sample minimum. A stale stream shows `--` after two seconds. This estimate can differ from UDP loss or the delivery rate of reliable commands.

Details show smoothed arrival jitter, application frame rates in KiB/s and the gap between the latest reported simulation clocks. Hosts see the worst peer values and total throughput. Clients also see pending edits, prediction rebases and repaired units. Unit counts accumulate per session. A changing skip count can reflect local predictions, mismatched layouts, outdated samples or oversized units.

## How synchronization works

- The host validates edits in order and owns each player's undo history. Clients immediately apply reversible, zero-cost building edits of up to 64 changes and 16 KiB per request. At 128 pending requests or 256 changes, further edits wait for confirmation. Islands, paid blueprints, state restoration, research, undo and redo always wait. An undo queued behind a rejected placement cannot remove an earlier building.
- An identical confirmation promotes the prediction without applying the edit twice. The host can return a short receipt to the author when it has verified the submitted bytes and the author has retained a copy. Other players receive the full edit. Disjoint edits can apply directly. Conflicting edits roll back predictions in reverse order and replay valid requests from world coordinates. Count checks exclude pending edits.
- Buildings refer to their island by its world origin. Restoring a whole island binds its buildings to the newly created parent. Clients check placement coordinates, orientation, definition and map counts. A mismatch triggers a guarded rejoin. Other mods that write directly to the map can bypass these checks.
- Host simulation steps share the authoritative order with edits. Clients advance in bounded steps. Research and inventory balances are reconciled on changes and periodically.
- When a peer has capacity, the host marks a target simulation tick roughly every 1.2 seconds. For that step, the game updates distant clusters using its prepare-save scheduling policy. No save is written by a checkpoint. Once jobs finish, the host samples before executing the next edits. Clients stop combining steps at the marker and compare only at the same tick.
- A batch carries up to 384 units or 48 KiB. The host checks recent edits and adjacent tiles, rotates through dynamic channels and scans up to 1,024 nodes with a soft 4 ms capture budget. A unit that needs an empty packet gets priority next time. Busy peers can miss a batch. Forcing distant clusters to catch up can add frame time in large factories.
- Belts retain their live slot objects. Signal networks match connectors by world position and direction. Constant sources include their configured value. Pipes include connected tank, provider and consumer volumes. Machines use an allowlist of built-in state types. The client skips mismatched layouts and predicted tiles, decodes into detached state, then applies and verifies each changed unit in place. If restoring a failed write also fails, it requests a fresh host save.
- Each batch covers part of the factory. Items and fluid levels may jump during a correction. Paths above 2,048 buildings, networks above 1,024 connectors and units exceeding a single packet are excluded. Trains, space transport and arbitrary third-party machines remain outside the coverage guarantee.
- LZ4-compressed commands and join snapshots use 32 KiB slices. Factory state batches and action packets over 16 KiB use a separate queue with 4 KiB slices. Each queue has a 32-slice acknowledgment window and sends up to eight slices per update. A later command can arrive early, but waits for earlier ordered data before execution. Placement and selection previews keep only the latest update per player and type at up to 10 Hz.
- Direct ENet uses three channels for commands, unreliable probes, cursors and repeats, and bulk data. Edits and time steps under 256 bytes get one extra unreliable copy on the next update. Only the exact next command can use this shortcut. The reliable original still controls acknowledgments and duplicate detection. Steam uses the same queue priorities over its existing transport with a 4 MiB send buffer. Full buffers postpone sends. Stalled transfers and queue overflows end the affected connection.

## Verification

Run the offline suite from the repository root after setting the build variables above.

```powershell
$env:HARMONY_PATH = Join-Path $mods '3720742050'
$env:MONOMOD_PATH = Join-Path $mods '3542712030'
dotnet build Shapez2Multiplayer.csproj -c Release -p:BaseIntermediateOutputPath=tmp/test/obj/ -p:OutputPath=tmp/test/build/
dotnet run --project tmp/test/NetworkTests/NetworkTests.csproj -c Release
dotnet run --project tmp/test/NetworkTests/NetworkTests.csproj -c Release -- --latency 5
dotnet run --project tmp/test/NetworkTests/NetworkTests.csproj -c Release -- --soak
```

The offline suite uses the installed managed assemblies, synthetic maps and native ENet loopback. It covers placement and deletion codecs, prediction limits, rejection and replay, independent undo history, short receipts, duplicate suppression, delayed bulk data, timeouts, inventory values and game method signatures. Factory checks use live game components with synthetic graph lookups. They exercise belt progress and empty slots, multi-layer shapes with different IDs, machine serializers, fluid flow and conservation, a wired logic circuit, dynamic signals, transaction rollback, time barriers and bounded scanning.

The optional latency run sends 100 placements at 20 per second per trial. A UDP loopback relay applies 100, 150 and 200 ms round-trip delays and independent 0%, 0.5% and 1% datagram loss probabilities in both directions. Three extra trials at 200 ms and 1% loss overlap placements with a 256 KiB or 1 MiB download or a 1 MiB upload of synthetic, incompressible data. Each round uses different seeds. `immediate` counts placements accepted into a simulated grid during the input update. `editP95Ms` measures time to ordered host confirmation. The relay also carries simulation steps, probes and factory packets. Each delivered batch checks 105 units, with five intentional differences.

The optional `--soak` run sends 1,200 placements over one minute. Each datagram independently gets 50–100 ms of one-way delay and a 1% drop probability, so arrivals can reorder. Each checkpoint checks 305 units. Both runs use native ENet over loopback. They exclude Unity rendering, a full game session and Steam.

Before using a long-running save, test on two machines with a copy of the factory.

1. Place a multi-layer blueprint, replace a building and move an island while the other player keeps it selected. Compare locations and rotations.
2. Delete the same belt simultaneously. Undo and redo a whole island with configured buildings. Verify each player's undo stack affects only their own edits.
3. Change a constant signal and buy research while another player builds. Compare inventories, levels and signals.
4. Join during a large transfer, disconnect during loading and rejoin. Check that the host resumes. Compare belt, pipe and logic behavior after running with different frame rates.
5. Repeat over Steam and direct ENet. Verify that manual recovery reloads the host's world and that only the host saves.
6. Cycle the network panel through all three modes. Check that the host displays both peers, that traffic updates, and that moving the camera to a different area does not stop checkpoints. Compare the same conveyor, wire circuit and fluid tank on each machine.

## License

The mod source retains the upstream [GNU GPL v3](LICENSE). The bundled ENet libraries originate from [ENet-CSharp](https://github.com/nxrighthere/ENet-CSharp). Game assemblies and external mod dependencies must be supplied locally.
