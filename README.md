# Shapez2Multiplayer · Community fork

**Experimental mod 1.2.1 for [shapez 2](https://store.steampowered.com/app/2162800/) 1.3.x.** Everyone must run the same build and game content. Protocol 3 is incompatible with both 1.2.0 and the original 1.1.9 mod. Back up the host save before testing.

This GitHub fork starts from [Bknibb's 1.1.9](https://github.com/Bknibb/Shapez2Multiplayer/commit/5ab336eb31018eefbc2cfbae90e6229f455c9e96). The networking changes draw on [ShaneYu's network improvements](https://github.com/ShaneYu/Shapez2Multiplayer/commit/8e1dce2727c4a175b3a3a199b1e40c553b36e35d), including per-peer retries, player IDs and camera jumps. This fork added host-authoritative synchronization on 2026-12-17 and client prediction on 2026-12-18.

## 使用说明

这是面向游戏 1.3 系列的实验版。所有人都要停用原版联机模组，安装相同版本的本分支和依赖。请先备份房主存档。新玩家加入和重新同步时，游戏会暂停并触发房主的正常存档流程。建议只和可信任的朋友测试。

- Windows 下把安装包中的 `Shapez2Multiplayer` 文件夹放进 `%USERPROFILE%\AppData\LocalLow\tobspr Games\shapez 2\mods\`，确认文件夹内直接包含 `manifest.json`。启用下方列出的依赖和联机模组，重启游戏。1.2.1 使用协议 3，房主与客户端要一起更新。
- 房主在暂停菜单点击 **HOST**。客户端可以用 Steam 邀请、好友列表或 **DIRECT CONNECT** 加入。**GO TO** 可以把镜头移到其他玩家的光标处。
- 普通建筑和传送带的放置、拆除、替换会先在本地显示。房主确认后才计入撤销记录。同一格发生冲突时，客户端会撤回受影响的预测，采用房主的结果，再重试仍有效的本地操作。
- 收费蓝图、平台、研究、撤销、重做和超出预测上限的修改要等房主确认。传输大蓝图时仍可继续普通铺设。为保持执行顺序，后续操作的最终确认可能延迟数秒。
- 发现地图差异时，客户端会尝试重新加入并获取房主存档。也可以在暂停菜单点击 **RELOAD HOST SAVE**。两次恢复至少间隔 120 秒，等待建筑操作确认期间按钮暂不可用。重新加入会清空该客户端的撤销历史。
- 已在本地 1.3.0-rc1 程序集上构建并运行离线测试。仍需要双机验证 Steam 邀请、大型工厂和长期运行时的传送带、管道与逻辑状态。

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

Copy the **Shapez2Multiplayer** folder from `bin/Release/` into the game's local mods directory. Keep `manifest.json` directly inside this folder. Enable the dependencies and this fork, then restart the game. Disable the original Workshop item `3723300107` on all peers. A local UI library build can override the default mod ID using `-p:UiLibModId=<id>`. Building this project does not install or upload anything to Steam.

## Play

Select **HOST** in the pause menu. Friends can join through Steam or use **DIRECT CONNECT** with the host's IP address on UDP port 7777. Use a trusted network. Direct connections have no password or account verification. The host owns the save and triggers a save when a player joins.

**GO TO** moves the camera to another player's cursor. **RELOAD HOST SAVE** returns a client to the menu and reconnects to receive a fresh snapshot. Recovery resets that client's undo history. There is a two-minute cooldown to prevent repeated reloads.

## How synchronization works

- The host validates edits in order and owns each player's undo history. Clients immediately apply reversible, zero-cost building edits of up to 64 changes and 16 KiB per request. At 128 pending requests or 256 changes, further edits wait for confirmation. Islands, paid blueprints, state restoration, research, undo and redo always wait. An undo queued behind a rejected placement cannot remove an earlier building.
- An identical confirmation promotes the prediction without applying the edit twice. The host can return a short receipt to the author when it has verified the submitted bytes and the author has retained a copy. Other players receive the full edit. Disjoint edits can apply directly. Conflicting edits roll back predictions in reverse order and replay valid requests from world coordinates. Count checks exclude pending edits.
- Buildings refer to their island by its world origin. Restoring a whole island binds its buildings to the newly created parent. Clients check placement coordinates, orientation, definition and map counts. A mismatch triggers a guarded rejoin. Other mods that write directly to the map can bypass these checks.
- Host simulation steps share the authoritative order with edits. Clients advance in bounded steps. Research and inventory balances are reconciled on changes and periodically. Independent simulation and early local edits can still cause differences in belt contents, pipes and logic.
- LZ4-compressed commands and snapshots use 32 KiB slices. Action packets over 16 KiB use a separate queue with 4 KiB slices. Each queue has a 32-slice acknowledgment window and sends up to eight slices per update. A later command can arrive early, but waits for earlier ordered data before execution. Placement and selection previews keep only the latest update per player and type at up to 10 Hz.
- Direct ENet uses three channels for commands, unreliable cursors and repeats, and bulk data. Edits and time steps under 256 bytes get one extra unreliable copy on the next update. Only the exact next command can use this shortcut. The reliable original still controls acknowledgments and duplicate detection. Steam uses the same queue priorities over its existing transport with a 4 MiB send buffer. Full buffers postpone sends. Stalled transfers and queue overflows end the affected connection.

## Verification

Run the offline suite from the repository root after setting the build variables above.

```powershell
$env:HARMONY_PATH = Join-Path $mods '3720742050'
$env:MONOMOD_PATH = Join-Path $mods '3542712030'
dotnet build Shapez2Multiplayer.csproj -c Release -p:BaseIntermediateOutputPath=tmp/test/obj/ -p:OutputPath=tmp/test/build/
dotnet run --project tmp/test/NetworkTests/NetworkTests.csproj -c Release
dotnet run --project tmp/test/NetworkTests/NetworkTests.csproj -c Release -- --latency 5
```

The offline suite uses the installed managed assemblies, synthetic maps and native ENet loopback. It covers placement and deletion codecs, prediction limits, rejection and replay, independent undo history, short receipts, duplicate suppression, delayed bulk data, timeouts, inventory values and game method signatures.

The optional latency run sends 100 placements at 20 per second per trial. A UDP loopback relay applies 100, 150 and 200 ms round-trip delays and independent 0%, 0.5% and 1% datagram loss probabilities in both directions. Three extra trials at 200 ms and 1% loss overlap placements with a 256 KiB or 1 MiB download or a 1 MiB upload of synthetic, incompressible data. Each round uses different seeds. `immediate` counts placements accepted into a simulated grid during the input update. `editP95Ms` measures time to ordered host confirmation. These tests run the mod's codecs and networking without Unity rendering, the full factory simulation or Steam.

Before using a long-running save, test on two machines with a copy of the factory.

1. Place a multi-layer blueprint, replace a building and move an island while the other player keeps it selected. Compare locations and rotations.
2. Delete the same belt simultaneously. Undo and redo a whole island with configured buildings. Verify each player's undo stack affects only their own edits.
3. Change a constant signal and buy research while another player builds. Compare inventories, levels and signals.
4. Join during a large transfer, disconnect during loading and rejoin. Check that the host resumes. Compare belt, pipe and logic behavior after running with different frame rates.
5. Repeat over Steam and direct ENet. Verify that manual recovery reloads the host's world and that only the host saves.

## License

The mod source retains the upstream [GNU GPL v3](LICENSE). The bundled ENet libraries originate from [ENet-CSharp](https://github.com/nxrighthere/ENet-CSharp). Game assemblies and external mod dependencies must be supplied locally.
