# 游戏大厅增强 / Game Lobby Enhance

《杀戮尖塔 2》**v0.115.0** 的联机大厅增强 —— 社区模组
[`sts2_lan_connect`（游戏大厅 / LAN Connect）](https://steamcommunity.com/sharedfiles/filedetails/?id=3749766330)
的**伴生模组**（companion mod）。

**创意工坊**：<https://steamcommunity.com/sharedfiles/filedetails/?id=3839101755> ·
**QQ 群**：1135970470 ·
[更新日志](docs/CHANGELOG.md) ·
[技术文档](docs/README.md)

---

## 这是什么

它是一个**运行期补丁**，不是替代品：

- 不含、也不替换社区模组的任何文件，只在 manifest 里声明依赖；
- 启动时用 Harmony 给已经加载的社区模组打补丁，社区模组照常从创意工坊更新；
- 清单里 `affects_gameplay: false` —— 装与不装的两台机器**不会**因为模组列表不一致而互相拒绝进房；
- 只读取游戏自身的公开 / 内部 API，**不改存档格式、不改协议、不伪造进度**。

**2.3.0 一共 20 项修复、11 个回滚分组。** 社区模组 0.6.4 已经自己适配了游戏 0.113，所以 0.113 的兼容层、
极速 / 恐惧的建房与准备页、房间卡片的模式标注都不再由本模组接手（1.x 里这些接管在 2.0.0 全部删除）。
2.3.0 为游戏 0.115.0 的两处宿主 API 变化补了第 19、20 项，并让 20 项在 `sts2_lan_connect` 0.6.4 与 0.6.5-alpha.1 上都能装上。

2.1.0 新加的 10 项：

1. **服务器池** —— 所有服务器的房间摆在同一个列表里，按「同版本 → 人多 → 延迟低」排序，卡片标出来源服务器；
2. **跨服加入** —— 点别家服务器的房间会先切服、复核房间仍在，再走原来的加入流程；
3. **建房自动选服** —— 建房前挑「延迟最低、允许建房、且能承载当前协议档位」的那台；
4. **建房手动选服** —— 面板里可折叠的一节，每行「名字 | 延迟 | 人数」，自动之后固定是置顶服（魔仙堡）；默认自动，选中后只在那台建房、切不过去就不建，选完自动收起；手机上可拖动滚动；
5. **进大厅直达房间列表** —— 不再先弹服务器选择器（右上角 SERVER 仍能打开）；
6. **「相同版本」筛选** —— 只显示与本机游戏版本相同的房间；
7. **聊天换服务器** —— 标题右边的 `‹ ›` 换着看不同服务器的公共频道，`⟳` 一键回置顶服；不切服、不退房、不写配置；
8. **公告跟随频道** —— 公告内容跟着聊天频道当前那台服务器走，外观与上游完全一致；
9. **手机滑动聊天** —— 滑动即滚动；长按 0.4 秒后松手不打开引用预览，也不选区不复制；PC 上拖拽仍是框选；
10. **局内聊天不再挡鼠标** —— 收起聊天时那行提示、收起的聊天面板和隐藏的聊天气泡都不再吞掉游戏右上角按钮的点击（2.3.0 起全平台）。

大厅自己没做的 6 项（11–15 在 2.0.0 就有，其中 15 在 2.1.0 改成了只保留新协议；16 是 2.2.0 补的）：

11. **结算页一键新开一局** —— 房主点一下，全房回到准备页；
12. **新开一局之后存档仍可续玩** —— 不会因为房间还记着上一局的存档键而读不回来；
13. **踢人 / 掉线之后照样能开局** —— 大厅的名册只能表达"有人加入"，减员后客户端会被判「Mod 不匹配」；
14. **读档不必按最初加入顺序进房** —— 大厅按"加入序 vs 存档序"逐位比较，同队换序就失败；
15. **建房对话框不再显示「联机协议」** —— 这一节整个摘掉。0.6.4 上固定按新协议建房；0.6.5-alpha.1 上只隐藏，默认/回退交给宿主的协议可用性；
16. **掉线重连后开局不再报错** —— 有人离开又回来时，房主与队友的房间列表顺序不同，随机数种子按各自的列表下标分配，开局会直接抛错中断；现在房主开场前按座位把列表排好，三端种子一致。

另外两件事：

17. **右侧那列不再塞满** —— 手机上把「ROOM DETAILS」那张只读信息卡收起来（房间/房主/人数/模式/版本/协议/状态这七行，左边房间卡上本来就有），腾出来的高度给频道聊天，**标题、消息区、输入框、发送按钮全部在框内**；被收起卡里的状态提示（加入失败之类）挪到了 ACTIONS 卡里，仍然看得见。
18. **聊天里的邀请码可以直接点** —— 大厅频道聊天里的 `STS2INV:` 邀请码显示成彩色胶囊（房间名 · 模式 · 人数），点它弹一次确认框，确认后切到那台服务器并加入；右边的「复制」复制原始邀请码。状态读大厅自己的房间快照，房间没了就显示「过时的房间」。

19. **聊天里的卡片预览在 0.115 上仍可用** —— 游戏 0.115 把 `CardModel.UpgradeInternal()` 改成带 `bool` 的签名，宿主的聊天卡片预览复制会因旧引用解析失败而退化成未知物品；本补丁只把那一处调用改为按游戏实际签名走反射的等价实现（升级等级照旧生效）。
20. **多人「安全放弃」在 0.115 上仍可用** —— 游戏 0.115 给 `RunHistoryUtilities.CreateRunHistoryEntry` 加了 `dreadStreak` 参数；本补丁接管宿主的「安全放弃」流程，`dreadStreak` 在更新进度前读取（与游戏原生顺序一致），其余确认、备份、进度、写历史、删档、清绑定等步骤都照宿主原流程执行。

2.3.0 相对 2.2.0 还修了 2.1.0 留下的这些问题（不新增修复项）：

- **手动刷新**现在会询问处于失败冷却中的服务器，完成后状态行显示「刷新完成：N 台服务器，M 间房（K 台未响应）」；全部冷却 / 全部无响应不再零请求报成功。池只把当前服务器的 read/create token 发给自己，不再发给池里的其它服务器；失败服务器的旧人数会清掉，0 ms 延迟不再当成未测。
- **当前服务器提示接近带宽上限时**，只要池里另有能承载当前协议的服务器，就自动切过去并继续打开建房面板（最多尝试 2 台）；切换期间点池内房间加入会先被挡下并提示稍候（邀请码的租约路径不拦），await 回来后发现已有房间 / 切服等并发动作就自动让路；没有可用服务器时才显示宿主原来的过载提示。
- **手机聊天**里点邀请胶囊 /「复制」也遵守 400 ms 长按、16 px 位移的门槛，滑走、长按或多指按下后松手不再误触发；0.6.4 上局内聊天每帧读取视口当前 hovered 控件（`GuiGetHoveredControl()`）维护悬停（覆盖消息行 / 按钮等 Stop 子控件），0.6.5 原生悬停不受影响；连续点「复制」不会把那一行永久点亮。
- **`sts2_lan_connect` 0.6.5-alpha.1** 下 20 项也都能装上（按宿主能力探测；不再强写协议 301，协议默认 / 回退由宿主决定；0.6.5 自带的掉线离开校验由宿主自己处理，本模组只保留 revision 跳号 / 重复快照的重新基线化）。
- **0.115.0 实测**：Windows 隔离 shadow 下，host 0.6.4 与 0.6.5-alpha.1 启动日志都是 `applied=20 ... skipped=0 failed=0`；smoke 两个宿主都 `OK (20 fixes applied ...)`、exit 0；`dotnet test` 105/105（ledger 37/37）。**Android 真机、0.6.5-alpha.1 的全部流量本轮未验证。**

完整清单见 [技术文档](docs/README.md)（20 项，每项都有 id、分组与注入点），
逐版本改动见 [更新日志](docs/CHANGELOG.md)。

## 可靠性设计

每个版本、每次社区模组更新，最常见的失败模式不是崩溃，而是**补丁悄悄没装上**。
所以这一版把「版本开关」整个拆掉了：

- 20 项修复各自实现 `ICompatFix`，在 `Applies()` 里一次性解析全部锚点（类型 / 方法 / 字段名逐个比对），缺哪个报哪个；
- 11 个 `FixGroup`，每组一个 Harmony id，某组失败只回滚自己那组，其它照常工作；
- 对不上时启动日志明确写 `skip <id>: missing: <具体锚点>`，而不是整体静默失效。

启动日志里能看到一行汇总：

`@
[lobby-enhance] summary: applied=20[...] skipped=0[] failed=0
`@

## 环境要求

| 项 | 要求 |
|---|---|
| 游戏 | Slay the Spire 2 **0.115.0**（本轮在 Windows 桌面版实测）；**0.113.1** 的元数据 / 安装 smoke 复核通过（完整 0.113 游戏进程本轮未重跑）；manifest 的 `min_game_version` 保持 **0.113.0**，不加版本闸门 |
| 社区模组「游戏大厅」 | `sts2_lan_connect` **0.6.4**（manifest 的 `min_version`，创意工坊必需物品，订阅本模组会自动装上）；本轮另在 **0.6.5-alpha.1** 上验证了安装 / 加载与局部池流程，全部流量未验证 |

> **谁需要装**：本机想看到这些改动就得装（服务器池、筛选、聊天、选服、手机操作都是本机补丁）。
> 其中三项与对局另一侧有关：「踢人 / 掉线后照样开局」「读档免排队」要求加入的那一端也装，
> 「一键新开一局」要求房主与加入方都装，否则只有装的那一边会回准备页。

> **0.6.4 起与更早的 0.6.3 房间不互通**（上游自己改了消息布局），房间里所有人要一起升。
> **Android 真机**本轮没有验证；0.6.5-alpha.1 是预发布版本，本轮只做了安装 / smoke / 局部实机路径，不代表全部流量已验证。

## 安装

创意工坊订阅即可（必需物品会自动订阅）。手动安装：

1. 把 `sts2_lobby_enhance.dll` 与 `sts2_lobby_enhance.json` 放进
   `<游戏目录>/mods/sts2_lobby_enhance/`（游戏按 `manifest.id + ".dll"` 找程序集，文件名不能改）；
2. 从旧版（`sts2_lan_connect_0113_fix`）升级时**先删掉旧目录**，两个 id 同时加载会打两套补丁；
3. 启动后在日志里搜 `[lobby-enhance]`，看到 `applied=` 那行就说明生效。

## 从源码构建

需要 .NET 9 SDK，以及已经安装的游戏（构建只**读取**游戏程序集）。

`@powershell
dotnet build src/Sts2LobbyEnhance/Sts2LobbyEnhance.csproj -c Release -p:SkipModCopy=true
`@

打发布件（写入 `packaging/content/` 与 `dist/`）：

`@powershell
pwsh -File packaging/build-content.ps1 -SkipBuild
pwsh -File tools/pack-release/pack-release.ps1
`@

`-p:Sts2Root=` 可以指向别的游戏安装目录。构建默认**不会**把产物复制进游戏的 `mods/`。

## 验证

`@powershell
dotnet test tests/Sts2LobbyEnhance.Tests/Sts2LobbyEnhance.Tests.csproj -c Release
dotnet run --project tools/smoke-test/smoke-test.csproj -c Release
dotnet run --project tools/contract-check/contract-check.csproj -c Release
`@

- `dotnet test`：**105 个用例 / 17 个测试类**。其中 37 个游戏依赖用例由 `GameDependentCoverageTests` 按名单核对，
  缺输入时会失败（不是静默跳过）；另有 5 个 `ReleasePackageTests` 用例在打包工作区 / 发布包 / 上游许可证缺失时
  可以跳过，缺输入同样会被门禁点名。
- `smoke-test`：加载**出货的** `packaging/content/sts2_lobby_enhance.dll`，跑 `Entry.RunSilently()`，
  断言 20 项 id、顺序、分组，以及每项至少有一处真实 Harmony 接缝（0.6.4 上 30 条、0.6.5-alpha.1 上 29 条，
  差异是 `new-protocol-only` 的旧 getter 只在 0.6.4 要求）。**它证明的是"补丁挂上了"，不证明行为正确**。
- `tools/` 下另有离线复现工具（`roster-probe` / `loadjoin-probe` / `savebinding-probe`），
  对着真实的社区模组与游戏程序集复现对应缺陷；发版前手工各跑一次（见 [上传流程](docs/UPLOAD.md)）。
- 上传包验收 `tools/pack-upload-kit/test-upload-kit.ps1` 有 35 条断言，**全程不联系 Steam**（需要上传器输出时用假上传器）。

**测试覆盖的边界（诚实说明）**：本轮（2.3.0，2026-12-15）在 **Windows 桌面版 0.115.0** 的隔离 shadow 上，
用 host 0.6.4 与 0.6.5-alpha.1 各做了一次真实启动：两边都是 `applied=20 ... skipped=0 failed=0`、`Loaded 2 mods`；
两个宿主的 smoke 都是 `OK (20 fixes applied ...)`、exit 0；本地 fixture 的服务器池刷新、手动刷新完成状态、
带宽告警自动切服也在 0.115.0 日志里出现过；`dotnet test` 105/105（ledger 37/37）。
**0.113.1 的元数据 / 安装 smoke 复核通过**（0.113.1 `sts2.dll` + host 0.6.4 → smoke `OK (20 fixes applied ...)`、30 条接缝；
refcheck 对 patch 与 0.6.4 / 0.6.5 宿主均 genuine=0、unexplained=0）；**完整 0.113 游戏进程本轮未重跑**。
**Android 真机本轮没有验证；0.6.5-alpha.1 只验证到安装 / 加载、smoke 与局部池 / 过载流程，全部流量未验证。**
0.115 的两项兼容行为仍只做元数据 / 轻量测试，真机完整卡片预览与安全放弃流程未跑。

## 目录结构

| 路径 | 内容 |
|---|---|
| `src/Sts2LobbyEnhance/` | 模组本体（`Scripts/` 按注入点分目录：Core / Restart / Tail / Filter / Pool / Chat / Touch / Ui） |
| `tests/` | xUnit 套件：契约、断点扫描、发布件、UI 几何、覆盖率门禁 |
| `tools/` | 离线复现与验证工具（每个都是独立可运行项目） |
| `packaging/` | 创意工坊上传工作区（`workshop.json`、封面、内容文件、条目 ID） |
| `docs/` | [技术文档](docs/README.md)、[更新日志](docs/CHANGELOG.md)、[上传流程](docs/UPLOAD.md)、调研记录 |

## 给「游戏大厅」维护者的说明

这个仓库存在的另一个目的，是让社区模组在跟进新游戏版本时**有现成的对照实现**可以抄。
相关背景已经通过 issue 提交给上游：

- [emptylower/STS2-Game-Lobby#44](https://github.com/emptylower/STS2-Game-Lobby/issues/44) ——
  0.113 的签名断裂清单与编译错误对照；
- [emptylower/STS2-Game-Lobby#45](https://github.com/emptylower/STS2-Game-Lobby/issues/45) ——
  结算页「新开一局」的设计与实现要点（该 issue 最初还提过「局中重开本层」，我们后来撤回了，
  原因见 issue 里的评论：房间中途有人掉线时它本来就失效，而那正是最需要它的场景）。

代码里对每一处上游行为都用**方法名与行为描述**标出来（不写行号：行号会随上游每次提交漂移，
而且本项目自己的注释规范不允许把行号写进源码）。默认基准是「游戏大厅」**0.6.4 的 GitHub 源码**；
需要引用具体位置时以该版本为准。如果有用得上的地方，按 GPL-3.0 直接取用即可，不需要额外授权。

## 关于 AI 参与

**这个项目的代码、文档与测试基本由 AI 编程代理编写**，由维护者负责定义需求、指定约束、
提供真机环境并逐项验收。所有对外结论都要求能指到「文件:行号」或日志行，未验证的部分会明确标注。

因为 AI 生成内容需要人来担保，所以：

- 每一次发版前必须跑通门禁（构建 → 内容 → 发布包 → 冒烟 → 测试 → 上传包验收），顺序见 [技术文档](docs/README.md)；
- 提交给上游的 issue / PR 都会在正文开头注明是 AI 提交；
- 发现 AI 写错的地方，会在对应文档里留下更正记录，而不是改掉历史。

## 许可

GPL-3.0，全文见 [`LICENSE`](LICENSE)（与上游 `STS2-Game-Lobby` 的 LICENSE 逐字节一致）。
本模组不打包社区模组的任何文件，但源码是对该 GPL-3.0 项目的衍生作品（所有修复都针对它的行为编写，
并通过反射调用它的内部成员），因此整体以 GPL-3.0 发布。
第三方声明见 [`docs/THIRD_PARTY_NOTICES`](docs/THIRD_PARTY_NOTICES)。

---

## English

A **companion mod** for the Slay the Spire 2 lobby mod
[`sts2_lan_connect` / LAN Connect](https://steamcommunity.com/sharedfiles/filedetails/?id=3749766330).
It ships no file of the official mod and replaces nothing: at runtime it Harmony-patches the loaded
official mod, which keeps updating from the Workshop as usual. `affects_gameplay: false`, so a patched
and an unpatched machine still join each other.

**2.3.0 is twenty repairs in eleven rollback groups.** The lobby mod's own 0.6.4 already supports game
0.113, so the compatibility layer, Blitz / Dread hosting and room-card labels are no longer ours (all of
that was removed in 2.0.0). In 2.3.0 two more companion repairs cover game 0.115.0's host-API changes
(`game-0115-card-preview`, `game-0115-safe-abandon`), and all twenty install on both
`sts2_lan_connect` 0.6.4 and the 0.6.5-alpha.1 prerelease. The rest of the set: a server pool listing
every server's rooms in one place, straight-to-list lobby entry, a same-game-version filter, switching
which server the public chat channel points at, a collapsible server picker inside the create-room
dialog, touch scrolling on the phone, one-click "new run" from the game-over screen, keeping that new
run's save loadable, re-baselining a shrunken roster, reordering a save-load join, and creating rooms
on the new protocol only (on 0.6.5-alpha.1 the host's own protocol availability decides the default).
2.2.0 added the compact mobile right column and the phone's touch rules; 2.3.0 adds an invite-code
capsule in the lobby chat and the two 0.115 repairs.

Verified in this release: Windows desktop 0.115.0 with host 0.6.4 and 0.6.5-alpha.1 — `applied=20`,
smoke exit 0, `dotnet test` 105/105 (ledger 37/37). 0.113.1 passed a metadata/install smoke recheck; the full 0.113
game process was not rerun. The two 0.115 compat repairs have metadata/lightweight tests only — the full in-game
card-preview and safe-abandon flows were not run. Not verified: Android devices, or all 0.6.5-alpha.1 traffic.

Build with `dotnet build src/Sts2LobbyEnhance/Sts2LobbyEnhance.csproj -c Release -p:SkipModCopy=true`,
verify with `dotnet test` plus `tools/smoke-test`. Details in [`docs/README.md`](docs/README.md).

**AI disclosure**: this project is written largely by AI coding agents under human review; every
published claim is expected to trace to a file and line, and unverified parts are marked as such.

GPL-3.0 — see [`LICENSE`](LICENSE).
