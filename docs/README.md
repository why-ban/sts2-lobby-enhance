# 游戏大厅增强 / Game Lobby Enhance

伴生模组（companion mod）：运行期用 Harmony 给社区模组 **「游戏大厅 / LAN Connect」（`sts2_lan_connect`）** 打补丁。
**不打包、不替换、不修改它的任何文件**，只在 manifest 里声明依赖，运行时在已加载的程序集里找到它。

- 目标游戏：**Slay the Spire 2 0.115.0**（本轮在 Windows 桌面版实测）；**0.113.1** 的元数据 / 安装 smoke 复核通过（完整 0.113 游戏进程本轮未重跑）；`min_game_version` 保持 **0.113.0**，不加版本闸门
- 依赖：**社区模组 0.6.4**（工坊 3749766330，已设为必需物品；manifest 的 `min_version`）；本轮另在 **0.6.5-alpha.1** 上验证了安装 / 加载与局部池流程，全部流量未验证
- 联机双方都要安装；`affects_gameplay` 保持 `false`（握手靠它判断两端是否一致）

## 它在做什么：20 项修复，11 个回滚分组

分组决定"一起失败的接缝"：组内任一项装不上就整组回滚（每组一个 Harmony id，`sts2_lobby_enhance.<组名小写>`）。

| # | id | 组 | 做什么 | 主要注入点（0.6.4 基准；0.6.5-alpha.1 的差异在备注里） |
|---|---|---|---|---|
| 1 | `roster-rebaseline` | Roster | 名册减员、revision 跳号或重复快照时把本地名册重新基线化；0.6.5 自带离开校验时「减员」交给宿主，跳号 / 重复仍由本项处理 | `LanConnectRosterAuthorityState.Accept` |
| 2 | `begin-run-order` | Roster | 开局前把房主房间里的玩家列表排成 slot 顺序，避免种子下标错位 | `StartRunLobby.BeginRunForAllPlayers` |
| 3 | `load-join-order` | LoadOrder | 读档加入前按存档下标原地重排 | `LanConnectTailMessageRuntime.RestoreLoadJoin` |
| 4 | `new-run-button` | NewRun | 结算页给房主注入「新开一局」 | `NGameOverScreen._Ready` |
| 5 | `new-run-save-binding` | NewRun | 新一局开始时清空 `HostedRoomSession.BoundSaveKey` | `RunManager.SetUpNewMultiplayer` |
| 6 | `new-protocol-only` | Modes | 0.6.4：隐藏「联机协议」一节并在读取点固定新协议 301；0.6.5：只隐藏，不再强写 301（默认 / 回退由宿主的协议可用性决定） | `LanConnectLobbyOverlay.BuildCreateDialog`（0.6.4 另有 `GetSelectedCreateProtocolId`） |
| 7 | `room-version-filter` | Filter | 筛选弹窗加「相同游戏版本」chip | `LanConnectLobbyOverlay.GetFilteredRooms` |
| 8 | `touch-chat-scroll` | Touch | 手机：滑动=滚动；长按 400 ms 后松手不打开引用预览（不选区、不复制）；这个 400 ms / 16 px 门槛也用于邀请胶囊与「复制」 | `LanConnectRichMessageView._Ready` / `OnGuiInput` / `RaiseReferencePressed` |
| 9 | `chat-server-switch` | Chat | 大厅聊天标题行：名称 + ⟳ + ‹ ›，切公共频道所连的服务器；首次进入自动连一次本服 | `LanConnectBasicChatPanel.UpdateAvailability` |
| 10 | `announcement-source` | Announce | 公告请求指向聊天频道当前那台服务器 | `LobbyApiClient.GetAnnouncementsAsync` |
| 11 | `server-pool-refresh` | Pool | 房间列表 = 全服池，完全接管刷新；手动刷新不因失败冷却跳过服务器，完成后显示「刷新完成：N 台服务器，M 间房（K 台未响应）」；整轮封口后才提交，失败计数只在成功轮清零，并先清零再重绘健康指示（不残留旧 ERROR / RETRY） | `LanConnectLobbyOverlay.RefreshRoomsAsync` / `_Process` / `BuildRoomMetaRow` |
| 12 | `server-pool-join` | Pool | 跨服加入：切服 → 复核房间仍在 → 走原加入流程；过载 bypass 的 probe / 切服期间，`BeginJoinPrefix` 在 lease 早退 / 非池化房间早退之后、同服早返回之前用 `PoolCreateFix.IsGuardBypassActive` 拦住池内普通 / 密码加入（含同服）并提示「正在切换大厅服务器，请稍候…」，不会打断正在进行的切服；带 lease 的邀请加入与非池化房间仍按原路放行 | `LanConnectLobbyOverlay.BeginJoinRoomAsync` |
| 13 | `server-pool-create` | Pool | 建房前选「延迟最低且能承载当前有效协议」的服务器；当前服被带宽闸门 block 且另有可承载候选时，自动切过去并打开建房面板（最多尝试 2 台），否则回放宿主原面板；每次 await 后重查已有房间会话 / 主机房 / 切服中 / `_actionInFlight` 四信号，任何为真即让路；0.6.5 用协议 availability 解析有效协议 | `LanConnectLobbyOverlay.CreateRoomAsync` + `HandleCreateRoomGuardDecision` |
| 14 | `server-pool-create-picker` | Pool | 建房面板里可折叠的服务器选择（显示延迟，默认自动）；0.6.5 也按 availability 取有效协议 | `LanConnectLobbyOverlay.BuildCreateDialog` / `OpenCreateDialogInternal` |
| 15 | `lobby-entry-direct` | Pool | 点「游戏大厅」直达房间列表，不弹服务器选择器 | `LanConnectServerSelectionStartup.Show` |
| 16 | `room-chat-hint-passthrough` | Chat | 局内：提示标签到浮层根的控件链不再吃点击；收起时把面板子树、隐藏时把气泡 wrapper 子树保存并设为 `Ignore`，展开 / 显示时恢复原值；0.6.4 每帧读 `viewport.GuiGetHoveredControl()`（缓存的最深 hovered 控件）+ 父链 `IsUnder` 判断指针是否在 `_panelFrame` / `_toggleButton` 下，再调宿主 `SetPanelHovered(bool)`（覆盖消息行 / 按钮等 Stop 子控件）；0.6.5 原生 `_frameHovered` 不动（全平台） | `LanConnectRoomChatOverlay.BuildUi` / `RefreshFromSource` |
| 17 | `compact-sidebar-layout` | Touch | 手机：收起只读的 ROOM DETAILS 卡（七行信息左边卡片上已有），高度让给频道聊天；状态提示挪进 ACTIONS | `LanConnectLobbyOverlay.BuildSelectedRoomDetailPanel` |
| 18 | `chat-invite-card` | Chat | 大厅侧栏聊天里的 `STS2INV:` 邀请码渲染成彩色胶囊（点它加入，手机同样走 400 ms / 16 px 门槛；多指按下会取消本次手势）+ 独立「复制」复制原始码；状态读池快照；切服 / 租约取消 / 连点复制已对齐宿主，只有租约 / 切服 token 取消才提示「大厅服务器已切换」，其它超时走通用失败 | `LanConnectBasicChatPanel.BuildMessageContent` / `_Ready` / `LanConnectRichMessageView.OnMetaClicked` |
| 19 | `game-0115-card-preview` | CardPreview | 0.115 把 `CardModel.UpgradeInternal()` 改成 `UpgradeInternal(bool silent = false)`；`Applies` 先预检 `ResolveCard` 的 IL 里确有该端口调用（缺失即 clean skip），再在 `ResolveCard` 上装 transpiler，把对 `ILanConnectModelDbPort.CreateCardPreviewCopy(object, int)` 的那次调用换成静态等价实现（`ToMutable` → 每级 `UpgradeInternal` → `FinalizeUpgradeInternal`）；有 `bool` 重载就传 `false`，否则走旧无参 | `LanConnectItemModelResolver.ResolveCard` |
| 20 | `game-0115-safe-abandon` | SafeAbandon | 0.115 的 `RunHistoryUtilities.CreateRunHistoryEntry` 多了 `int dreadStreak`；prefix 接管 `AbandonCurrentRunAsync`，流程照宿主源码：0.115 分支先读 `AscensionHelper.GetDreadStreak(run)`，再 `UpdateProgressWithAbandonedRun`，最后写历史（与游戏原生顺序一致）；只有历史写入按游戏声明的 4 参 / 5 参重载走反射 | `LanConnectMultiplayerSaveCompatibility.AbandonCurrentRunAsync` |

19–20 与 0.6.5 适配都不看版本号：是否接管由锚点 / 签名能力决定（游戏是否声明 `UpgradeInternal(bool)`、
`CreateRunHistoryEntry(..., int, PlatformType)`，宿主是否有 `LanConnectCreateProtocolAvailability`、
`RecordLobbyDeparture` 等）。缺锚点 → clean skip。

每个修复都在 `Applies()` 里一次性解析全部反射锚点，缺哪个报哪个（clean skip）；补丁体各自 try/catch 包住节点读写，
只有取参与前置判断在 try 外。`Applies()` / `Apply()` 里没有任何 Godot 调用，所以冒烟测试能在没有 Godot 的进程里跑它们。

## 玩家看到的变化

- **服务器池**：打开「游戏大厅」看到的是所有服务器的房间，卡片标出来源；点别的服务器的房间会切服加入。
- **手动刷新**：会重新问全部服务器（包括还在失败冷却里的），完成后状态行给出「刷新完成：N 台服务器，M 间房（K 台未响应）」；
  全部冷却 / 全部无响应会如实报失败并保留上次列表，不再零请求报成功。
- **「相同版本」筛选**：只比游戏版本，不比 Mod 版本、不比协议档位。
- **聊天换服务器**：标题行 ‹ › 切公共频道所连的服务器，⟳ 回置顶服；公告跟着频道走。首次打开大厅时自动连一次本服
  （上游只在「选服务器」对话框里连频道，而大厅入口已经不弹那个对话框）。
- **建房选服务器**：面板里可折叠的一节，每行显示「名字 | 延迟 | 人数」，「自动（延迟最低）」之后紧跟置顶服（魔仙堡），其余按延迟排；
  默认自动，手动选中后只在那台建房、切不过去就不建，选完自动收起；手机上这一节可触摸拖动滚动；
  选择**不记忆**，每次打开都回到自动。
- **当前服务器带宽告警时**：池里还有能承载当前协议的服务器，就自动切过去并继续打开建房面板；
  没有可用候选时才显示宿主原来的过载提示。
- **建房对话框不再显示联机协议**：0.6.4 上默认按新协议建房（没有独立 tail 运行时的那一侧仍保留上游选择，能建房优先）；
  0.6.5-alpha.1 上只隐藏这一节，默认 / 回退由宿主按协议可用性决定，本模组不再强写 301。
- **手机**：滑动即滚动；长按 0.4 秒后松手不打开引用预览，既不选区也不复制；更短的点击仍按上游打开引用预览；
  点邀请胶囊 /「复制」同样要满足 400 ms / 16 px 门槛，滑走或长按后松手不触发。
- **手机右列装得下聊天了**：收起「ROOM DETAILS」那张只读卡，频道聊天的标题 / 消息区 / 输入框 / 发送按钮在手机上完整显示；
  卡里的状态提示（加入被拒、切服失败等）挪进 ACTIONS 卡，仍然可见。桌面端不变。
- **局内**：提示行、收起的面板、隐藏的气泡 wrapper 不再挡住游戏右上角的按钮（全平台；0.6.4 每帧读 `GuiGetHoveredControl()` 的当前结果维护悬停，消息行 / 按钮等 Stop 子控件也算在面板 / 气泡内；0.6.5 原生悬停不受影响）。
- **结算页**：一键新开一局、全房回准备页；新开之后存档仍可续；踢人 / 掉线后照样能开局；读档不必按原顺序进房。
- **游戏 0.115 的两处宿主 API 变化**：聊天卡片预览与多人「安全放弃」由 19、20 项按游戏实际签名接管。
- **0.6.5-alpha.1**：20/20 applied；建房选服、建房面板选服、隐藏协议节与掉线重开校验的让位都在（按能力探测）。

## 验证边界（本轮 2.3.0，2026-12-15）

**已证实**（Windows 桌面版 0.115.0，隔离 shadow，不写真实存档）：

- host **0.6.4** 与 **0.6.5-alpha.1** 各一次真实启动，日志均为 `summary: applied=20[...] skipped=0[] failed=0`、`Loaded 2 mods`。
- smoke 对两个宿主二进制均 `OK (20 fixes applied from sts2_lobby_enhance.dll)`、exit 0；
  0.6.4 检查 30 条接缝，0.6.5-alpha.1 检查 29 条（后者没有 `GetSelectedCreateProtocolId`，按能力只要求 `BuildCreateDialog`）。
- `dotnet test`：**105 通过，0 失败，0 跳过**（17 个测试类）；ledger 37/37；build 0 警告 0 错误。
- 本地多服务器 fixture：两台 fixture 的 `/rooms` 请求、约 8 秒自动刷新并出现新房间、`/health` / `/probe` / `/announcements`；
  0.6.4 上多次手动刷新的「刷新完成…」状态行；0.6.4 两次与 0.6.5 一次的带宽告警自动切服日志。
- **0.113.1 的元数据 / 安装 smoke 复核通过**：用 `tools/roster-probe/bin/Release/net9.0` 下的 0.113.1 `sts2.dll`
  （sha256 `62ECBE91…C0B4A9C3`）+ host 0.6.4 跑 smoke → `OK (20 fixes applied from sts2_lobby_enhance.dll)`、exit 0、30 条接缝全 PATCHED；
  审计另用该 `sts2.dll` 跑 refcheck：patch genuine=0 / generic=0 / unexplained=0，host 0.6.4 与 0.6.5-alpha.1 均 genuine=0。

**未验证**（不要写成已验证）：

- **Android 真机**本轮没有跑；
- **0.6.5-alpha.1 的全部流量**：只验证了安装 / 加载、smoke、本地池刷新与过载切换这一小段，其它聊天 / 建房 / 加入 / 名册流程没有全部实测；
- **完整 0.113 游戏进程本轮未重跑**（0.113.1 只做了元数据 / 安装 smoke 复核）；
- 0.115.0 的完整 UI 交互（除 e2e 点到的路径）；**0.115 的两项兼容行为仍只做元数据 / 轻量测试**（`Game0115CompatTests` 等），
  真机完整卡片预览与安全放弃流程未跑。

## 门禁（顺序不可颠倒，工作目录 `work/companion`）

```
dotnet build src\Sts2LobbyEnhance\Sts2LobbyEnhance.csproj -c Release -p:SkipModCopy=true
pwsh -NoProfile -File packaging\build-content.ps1 -SkipBuild
pwsh -NoProfile -File tools\pack-release\pack-release.ps1 -Force
dotnet run --project tools\smoke-test\smoke-test.csproj -c Release
dotnet test tests\Sts2LobbyEnhance.Tests\Sts2LobbyEnhance.Tests.csproj -c Release
pwsh -NoProfile -File tools\pack-upload-kit\pack-upload-kit.ps1 -Force
pwsh -NoProfile -File tools\pack-upload-kit\test-upload-kit.ps1
```

期望值：build 0 警告 0 错误；smoke 打印 `OK (20 fixes applied)` 且 20 项 id / 分组 / 接缝全绿（0.6.4 30 条、0.6.5-alpha.1 29 条）；
`dotnet test` **105 通过 / 0 跳过**（ledger 37/37）；上传包验收 35 条全过（**不联系 Steam**）。

- `build-content` 必须紧跟 `build`：测试断言"出货 DLL 与当前构建逐字节一致"。
- `pack-release` 必须在 `dotnet test` 之前：那条「dist 里的 zip 与 content 逐字节一致」的测试在 dist 为空时会跳过，
  跳过的测试仍然算绿——先打包再跑测试，它才真的在断言（`GameDependentCoverageTests` 会把缺的输入点名报错）。
- 测试里的"反假绿"门禁会核对 37 个游戏依赖型用例**真的执行过**（不是被 skip 掉）。
- `pack-upload-kit.ps1` 的默认上传器目录（`%TEMP%\sts2uploader\extracted`）2026-12-15 不存在；本轮门禁通过
  `-UploaderSource D:\zhuanban\sts2m\work\lead\_uploader-source-2.3.0` 指向一份本机三件套（版本是否官方 v0.2.0 未确证）。

## 为什么 0.113 没有兼容层，而 0.115 有两项

2.0.0 起上游 0.6.4 自己适配了游戏 0.113，原先 8 项接口适配（join-flow / join-screen-modes / host-wire /
tail-error-paths / abandon-run / extra-game-modes / room-card-pill / unlock-extra-modes）全部删除。
**本版不接管任何 0.113 接口适配，也不提供解锁极速 / 恐惧的捷径**；那些是上游自己的事。

2.3.0 新增的两项是对 **0.115.0** 的（宿主 0.6.4 与 0.6.5-alpha.1 都还调用旧签名）：

- `game-0115-card-preview`：0.115 把 `CardModel.UpgradeInternal()` 改成 `UpgradeInternal(bool silent = false)`；
  宿主的聊天卡片预览复制在旧调用点解析失败。本项只替换那一处端口调用，其余流程与缓存不动。
- `game-0115-safe-abandon`：0.115 给 `RunHistoryUtilities.CreateRunHistoryEntry` 增加 `int dreadStreak`；
  宿主的「安全放弃」状态机解析失败。本项 prefix 接管入口并按宿主源码逐步执行，只把历史写入按新签名反射调用。

## 不做什么

- 不改上游「原版名单模板最多 4 条」这条线。它不是人数上限：房间支持 2～8 人（`LanConnectConstants.ProtocolMaxPlayers = 8`、
  服务端 `MaxSupportedRoomPlayers = 8`），真正的名单在快照载体里，5～8 人时客户端从快照重建全部玩家（离线实测：
  模板 4 条、`Restore` 返回 8 人、真实座位 0～7）。而把模板改成 N 条会让**没装本模组**的对端拒收整条消息
  （`Validate` 要求模板条数 = `min(4, 名册人数)`，实测报 `Vanilla projection count 8 differs from 4`），
  破坏的正是「装与不装必须能同房」这条底线。

- 不打包、不替换、不修改上游 `sts2_lan_connect` 的任何文件
- 不写 `config.json`（切服 / 建房是上游自己的语义）
- 不接管客户端与房间握手、不伪造协议 offer
- 不给游戏版本加闸门：`min_game_version` 保持 **0.113.0**；本轮在 0.115.0 上验证，不靠版本号分支

## 许可

GPL-3.0，全文见 `../LICENSE`（与上游 STS2-Game-Lobby 的 LICENSE 逐字节一致）。
本项目的源码是对该 GPL-3.0 项目的衍生作品：所有修复都针对它的行为编写，并通过反射调用它的内部成员。
第三方组件与不分发声明见 `THIRD_PARTY_NOTICES`。
