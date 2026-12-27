# Relicable（国服中文版）

> **上游仓库：** https://github.com/OmegaJackie/Relicable
>
> 本文档以上游 README 的中文本地化整理为基础，并追加本分支（fork）的全部修复记录。
> 上游 © OmegaJackie，AGPL-3.0。

面向《最终幻想14》**重生之境（A Realm Reborn）黄道古武任务线**的数据驱动自动化引擎，
以 [Dalamud](https://github.com/goatcorp/Dalamud) 插件形式运行。

Relicable 像你本人一样推进古武：从游戏内存读取真实进度，挑选下一个目标，再通过 IPC
调度你已经在用的伴生插件——vnavmesh 负责移动，BossMod Reborn 或 Rotation Solver Reborn
负责战斗，AutoDuty 负责副本，Lifestream 负责城际传送，TextAdvance 负责对话——逐步执行。
进度不做缓存，每次启动都重新推导，所以过期的状态文件不会让它做出错误判断。

---

> ## ⚠️ 使用前必读
>
> **使用本插件违反《最终幻想14》用户协议。**
>
> Square Enix 禁止自动化游戏操作的第三方工具。Relicable 会自动移动、战斗、参与 FATE、
> 排本、与 NPC 交互以及向商人购买。
>
> 本软件为非官方插件，与 Square Enix 无关，也未获其认可。你对自己运行的软件以及账号
> 发生的一切负全部责任。作者不承担任何责任——详见 [LICENSE](LICENSE)。

---

## 当前状态

Relicable 仍在持续开发，任何人都可以免费安装使用。请预期某些步骤会卡住、某些目标需要
手动补一下，以及不同版本之间行为可能变化。附带调试日志的 Bug 报告非常有价值——见
[报告问题](#报告问题)。

## 覆盖范围

| 阶段 | Relicable 做什么 |
| --- | --- |
| **复苏的上古武器**（基础古武） | 按任务序列精确推进整条任务线。唯一无法自动完成的一步——购买/制作职业武器并镶嵌两颗 III 级魔晶石——会以带标注的任务形式给出，附市场板搜索链接与 Artisan 制作清单。 |
| **天极（Zenith）** | 报告物品门槛（冶炼炉处 3 个萨维奈灵药）以及每把武器的交易消耗，并自动完成冶炼炉兑换。 |
| **魂晶（Atma）** | 在十二个魂晶区域逐个刷 FATE，随后完成加尔赞的天极→魂晶强化。可选委托 Croizat's Bundle of Tweaks 的 Fate Tool Kit 执行刷取。 |
| **黄道文书（Animus）** | 购买每本黄道文书，完成其中的敌人、副本、FATE 与理符条目——包括需要与 NPC 对话才能开启的 FATE，以及有前置 FATE 限制的 FATE。 |
| **新星（Novus）** | 在星极球规则上做最省材料规划，按 Universalis 实时定价，从背包与雇员处取材。并包含亚历山大石藏宝图刷取。 |
| **奈克萨斯（Nexus）** | 从已装备的古武读取真实的 0/2000 光之辉度，刷指定副本直至充满。 |
| **黄道勇士（Braves，iLvl 125）** | 规划材料任务并跑对应副本。购物清单按 Universalis 实时定价，可从雇员处取出任意材料——单件、一组或整张清单。 |
| **佐迪亚克（Zeta）** | 从已装备武器读取 12 玛哈特玛计数器，执行刷取与镶嵌循环。 |

## 安装

### 加入卫月插件库安装（推荐）

把下面的库链添加到卫月，即可从插件列表里安装 **Relicable**：

1. 游戏内运行 `/xlsettings` → **实验性功能**。
2. 在 **自定义插件仓库** 下添加库链：

   ```
   https://raw.githubusercontent.com/noidontwantowork/DalamudPlugins/main/pluginmaster.json
   ```

   > 库的 GitHub 页面：<https://github.com/noidontwantowork/DalamudPlugins/blob/main/pluginmaster.json>
   > （同一个库还收录了其他插件；只想加本插件，也可以直接添加本插件独立的仓库
   > `https://raw.githubusercontent.com/noidontwantowork/Relicable/main/repo.json`。）

3. **保存**，然后打开 `/xlplugins` 安装 **Relicable**。
4. 运行 `/relic` 打开主窗口。

若在列表里看不到测试版本，请在 `/xlsettings` → 实验性功能中启用 **获取插件的测试版本**。

### 从源码构建

需要 Windows、.NET 10 SDK，以及可用的 Dalamud 开发环境。仓库自带
`src/ECommons` 本地副本，`src/Relicable/Relicable.csproj` 通过 `ProjectReference`
直接引用它，无需另外拉取。

```powershell
cd src\Relicable
dotnet build Relicable.csproj -c Release -p:Platform=x64 `
  -p:DalamudLibPath="%APPDATA%\XIVLauncherCN\addon\Hooks\dev\"
```

构建产物位于 `src\Relicable\bin\Release\`。

## 伴生插件

Relicable 调度其他插件，而不是重新实现它们。请从各自仓库安装；`/relic config` →
**依赖** 页会显示实时状态，并为每个插件提供一键复制仓库地址的按钮。

**必需。** 缺少任何一个 Relicable 都不会启动，且每个都承担着没有替代方案的一环——
移除任何一个都会破坏自动化循环，而不是让其降级：

- **vnavmesh** —— 全部移动与寻路。
- **战斗后端**，三选一：
  - **BossMod Reborn**（默认，无需其他战斗插件），
  - **Rotation Solver Reborn**，或
  - **[Wrath Combo](https://github.com/PunishXIV/WrathCombo)**。
- **AutoDuty** —— 副本内的一切：基础古武的试炼、黄道文书副本、黄道勇士副本，以及
  奈克萨斯/佐迪亚克的副本刷取。把副本交给 AutoDuty *就是* 机制本身——没有它这些步骤
  会直接失败，古武线的很大一部分根本无法运行。
- **Lifestream** —— 城市与以太网传送。
- **TextAdvance** —— 对话与任务交付。请全局启用。

每个插件在 `/relic config` → **伴生** 中都有独立开关。关掉某个开关会让它不再阻止
启动（想自己操作那部分时的逃生通道），但依赖它的步骤会失败。

**可选：**

- **AutoRetainer** —— 让新星与黄道勇士规划器看到雇员持有的物品，并在 Relicable
  自己操作召唤铃时自动暂停。
- **Artisan** —— 为基础古武的职业武器步骤生成制作清单。
- **Croizat's Bundle of Tweaks** —— 另一种魂晶 FATE 刷取后端。

## 使用

| 命令 | 打开 |
| --- | --- |
| `/relic` | 主窗口——进度、阶段、开始/停止 |
| `/relic config` | 设置与依赖状态 |
| `/relic novus` | 新星魔晶石规划器 |
| `/relic braves` | 黄道勇士材料任务规划器 |
| `/relic questmap` | 复苏的上古武器任务地图 |

点击 **开始**，它会推进最低的未完成阶段。想重刷已经通过的阶段，请在主窗口把阶段选择
切换为 **手动**。

## 报告问题

Bug 与功能请求都走 [GitHub Issues](https://github.com/noidontwantowork/Relicable/issues)。

Bug 模板会询问真正决定报告是否可处理的信息：

- Relicable 与 Dalamud 版本
- 你的职业，以及它当时所处的阶段与目标
- 使用的战斗后端
- **开启调试日志后的 `/xllog` 输出** —— 在 `/relic config` → **诊断** 中开启，
  复现问题后附上日志

没有日志的报告通常无法处理，因为大多数失败是某个具体步骤与实时游戏状态不一致，
而日志是它当时所见内容的唯一记录。

## 构建与贡献

- `src/Relicable/` —— 插件本体。`Steps/` 存放每类步骤的执行器；`Data/` 存放目标 JSON
  与生成的表格；`External/` 存放伴生插件的 IPC 封装。
- `src/ECommons/` —— 随仓库携带的 ECommons 本地副本，通过 ProjectReference 编译。
- `tools/` —— 从 XIVAPI 派生理符与任务表格的 Python 生成器及其校验器。请重新生成，
  不要手工编辑 `Data/*.Generated.cs`。
- `Relicable.csproj` 中的插件版本每次改动都会递增，以便开发安装能明显重载。

## 许可

Relicable 版权所有 (C) 2026 OmegaJackie，以 [AGPL-3.0](LICENSE) 授权。
如果你把修改版作为网络服务运行，必须公开你的源代码。第三方组件及其声明列于
[NOTICE.md](NOTICE.md)。

---

## 本分支修复记录

> 本节记录本 fork 相对上游的全部修复。后续若对已有修复做了进一步修改，或新增修复，
> 直接在本节对应条目上更新或追加，不另起新节。

### 一、任务交付（Request / JournalResult / SelectString）

1. **普通道具交付自动填充**
   任务交付窗口（`Request`）只会自动填充 Key Item，普通道具（武器、材料）必须由玩家
   手动点选放入交付槽。旧逻辑只点 Hand Over、从不填充，导致交付窗口"一闪而过"、道具
   留在背包/军械库、任务不推进，并无限重试。现在会按步骤目标（`TurnInItemIdFor`）把
   目标道具从背包/军械库移入交付槽（`InventoryType.HandIn`），再点 Hand Over。

2. **交付确认全链路处理**
   补齐 `SelectString`（是/否）、`JournalResult` 完成按钮与 `SelectYesno` 的处理。
   只有确认之后任务序列才会推进，避免把"对话结束"误判成"已交付"。

3. **Hand Over 按钮空引用崩溃修复**
   `HandOverRequest()` 在国服客户端读取 `AtkComponentButton.IsEnabled` 时，若
   `AtkComponentBase.OwnerNode` 为空会抛 `NullReferenceException`，并冒泡中断整个
   `Plugin.OnUpdate` 循环。改为安全取按钮（`GetComponentButtonById(14)` + 判空
   `OwnerNode` / `AtkResNode` + `try/catch`），取不到时返回失败而不是崩溃。

### 二、天极兑换（冶炼炉 / ShopExchangeItem）

4. **支持国服版兑换界面**
   国服 `ShopExchangeItem` 使用树形列表（`AtkComponentTreeList`），且节点类型编码为
   `1000 + ComponentType`（国际服为 `10000 +`），旧代码按普通列表与 `NodeType.Component`
   查找，一个行都匹配不到。现在按树形列表读取行（`Items.Count` / `StringValues[0]`），
   不再把树形列表强转成普通列表调用行接口——那样会触发原生访问违例，让卫月直接崩溃。

5. **按物品 ID 精确选行**
   用游戏内存 `AgentShop.ItemReceive[i].ItemId`（每行产出的天极武器）与当前职业的天极
   武器 ID 匹配，定位行号后用 `SelectItem` + `DispatchItemEvent` 选中，不再依赖猜测的
   行号或行文本。

6. **兑换触发改走窗口回调**
   国服 `ShopExchangeItem` 窗口里没有真正的"兑换"按钮（唯一的按钮是职业筛选，按下去只会
   把列表筛成当前职业），旧逻辑点按钮永远兑换不了。现在选好天极行后用窗口回调
   `Callback.Fire(addon, true, 0, 行号, 1)` 触发兑换，并依次回退到双击行事件
   （`ListItemDoubleClick`）与按钮兜底；兑换确认框（`ShopExchangeItemDialog`）照旧确认。
   已移除"唯一可用按钮"兜底，避免误按筛选按钮。

7. **兑换后先关闭界面再装备**
   兑换成功后，旧逻辑不关闭兑换窗口就开始换装，游戏持续报"现在无法更换装备"并刷屏。
   现在先关闭 `ShopExchangeItem` / `ShopExchangeItemDialog` / `ShopExchangeCurrency` 等
   窗口，确认窗口全部关闭后才开始装备天极。

### 三、阶段推进

8. **基础古武判定按当前职业**
   旧逻辑只要任意职业的古武任务在进行，就判定"当前职业还该做基础古武"，导致已完成初始
   古武的职业点击开始后报"初始古武已经完成，此职业没有起始阶段的工作"。现在按当前职业
   进行/已完成状态判断。

9. **天极门控改为全量持有扫描**
   基础古武完成后，游戏把完成的武器以**未装备**状态交还到背包/军械库。旧逻辑只看装备中
   的武器，误判天极已完成，直接跳去刷魂晶；而魂晶 FATE 只有在装备天极时才计数，结果
   永远刷不出。现在扫描全部持有位置，未天极时强制先完成天极兑换。

10. **停止再开始不再跳过天极**
    点"停止"再"开始"时，若天极已兑换但尚未穿上，启动阶段会先把天极武器装备到身上，
    再进入魂晶阶段。

11. **天极交易前把武器搬进背包**
    冶炼炉交易列表只读取背包，旧逻辑可能把半成品留在军械库而交易窗口列不出。现在交易
    前会把本次要交易的目标武器移入背包。
