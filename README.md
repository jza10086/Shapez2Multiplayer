# Shapez2Multiplayer · Community fork

**Experimental mod 1.2.0 for [shapez 2](https://store.steampowered.com/app/2162800/) 1.3.x.** Everyone must run the same build and game content. Protocol 2 is incompatible with the original 1.1.9 mod. Back up the host save before testing.

This GitHub fork starts from [Bknibb's 1.1.9](https://github.com/Bknibb/Shapez2Multiplayer/commit/5ab336eb31018eefbc2cfbae90e6229f455c9e96). The networking changes draw on [ShaneYu's network improvements](https://github.com/ShaneYu/Shapez2Multiplayer/commit/8e1dce2727c4a175b3a3a199b1e40c553b36e35d), including per-peer retries, player IDs and camera jumps. The new synchronization protocol, fixes and tests were added in this fork on 2026-12-17.

## 使用说明

这是面向游戏 1.3 系列的实验版。所有人都要停用原版联机模组，安装相同版本的本分支和依赖。请先备份房主存档。新玩家加入和重新同步时，游戏会暂停并触发房主的正常存档流程。建议只和可信任的朋友测试。

- 房主在暂停菜单点击 **HOST**。客户端可以用 Steam 邀请、好友列表或 **DIRECT CONNECT** 加入。
- 客户端的建筑操作需要等待房主确认。两人同时修改同一个目标时，失效的操作会被拒绝。**GO TO** 可以把镜头移到其他玩家的光标处。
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

- Clients request edits. The host resolves them against the current map, executes them in order and broadcasts successful edits to everyone, including the requester. Each player has an independent undo history. A stale target rejects the request before replay. Placement waits for a network round trip.
- Buildings refer to their island by its world origin. Restoring a whole island binds its buildings to the newly created parent. Clients check placement coordinates, orientation, definition and map counts. A mismatch triggers a guarded rejoin. Other mods that write directly to the map can bypass these checks.
- Host simulation time travels in the same reliable stream as edits. Clients advance in bounded steps. Research and inventory balances are reconciled on changes and periodically. Independent game simulations can still diverge in belt contents, pipes and logic.
- Each peer has a reliable FIFO, LZ4 compression, 32 KiB slices and a 32-slice acknowledgment window. Each update sends up to eight slices per peer. The Steam send buffer is 4 MiB. A full buffer postpones a send. Queue overflow or a stalled transfer ends that connection. Cursor updates use a separate unreliable path. Oversized placement previews are hidden while actual edits still use the full reliable stream.

## Verification

Run the offline suite from the repository root after setting the build variables above.

```powershell
$env:HARMONY_PATH = Join-Path $mods '3720742050'
$env:MONOMOD_PATH = Join-Path $mods '3542712030'
dotnet build Shapez2Multiplayer.csproj -c Release -p:BaseIntermediateOutputPath=tmp/test/obj/ -p:OutputPath=tmp/test/build/
dotnet run --project tmp/test/NetworkTests/NetworkTests.csproj -c Release
```

The tests use the installed managed assemblies, synthetic maps and native ENet loopback. They exercise cross-map parent IDs, stale delete framing, inventory values above 32 bits, broadcast failures, undo and redo history, congestion, sequence gaps, timeouts, version ranges and game method signatures. They do not launch Unity or log in to Steam.

Before using a long-running save, test on two machines with a copy of the factory.

1. Place a multi-layer blueprint, replace a building and move an island while the other player keeps it selected. Compare locations and rotations.
2. Delete the same belt simultaneously. Undo and redo a whole island with configured buildings. Verify each player's undo stack affects only their own edits.
3. Change a constant signal and buy research while another player builds. Compare inventories, levels and signals.
4. Join during a large transfer, disconnect during loading and rejoin. Check that the host resumes. Compare belt, pipe and logic behavior after running with different frame rates.
5. Repeat over Steam and direct ENet. Verify that manual recovery reloads the host's world and that only the host saves.

## License

The mod source retains the upstream [GNU GPL v3](LICENSE). The bundled ENet libraries originate from [ENet-CSharp](https://github.com/nxrighthere/ENet-CSharp). Game assemblies and external mod dependencies must be supplied locally.
