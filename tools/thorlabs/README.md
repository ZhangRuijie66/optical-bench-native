# tools/thorlabs — Thorlabs 官方 STEP 模型工具链

模型包在 `src/OpticalBench.Core/Assets/Thorlabs/models.json` + `models.bin`（`OfficialModels` 的嵌入资源），
来源清单在 `tools/thorlabs/manifest.json`。所有脚本是纯 Python（`C:\Python311\python.exe`，需要
`OCP`（cadquery-ocp）+ numpy）。

| 脚本 | 干什么 | 什么时候用 |
|---|---|---|
| `fetch_steps.py` | 抓取 Thorlabs 官方 STEP（按型号重命名为 `<型号>.step`），登记 sha256/来源到 `manifest.json` | 新增型号时，先把官方 STEP 抓下来 |
| `convert_step_models.py` | **全量重生成**模型包：按 `SPECS` 逐条网格化 / 归一化 / 编码，写出 `models.json` + `models.bin` | 从零重建整个包；或大改 `SPECS` 后 |
| `append_models.py` | 追加模式：把若干 STEP 转成**新的** key 追加到现有包末尾（既有条目/既有 bin 前缀逐字节不变，带严格自检） | 给现有包加 1~N 个新模型，不想动既有条目 |
| `split_models.py` | 按实体拆分：`TopExp_Explorer(shape, TopAbs_SOLID)` 的编号按配置分组，每组出一个新条目追加（复用 `append_models` 的网格化/编码/自检） | 一个型号要拆成多份网格（frame + cell）时；先在本脚本的副本上产出临时 key 的条目 |
| `repack_models.py` | 重建模型包：删掉整体条目、用拆分件顶替原 key、加 `<key>-CELL`；其余条目**原始字节**原样搬运并重排偏移 | 拆分件要顶替既有 key 时（追加模式不能覆盖既有 key）——在 `split_models.py` 的产物之后跑 |

## 常规流程

**新增一个普通型号（不拆）**：`fetch_steps.py` → `append_models.py`（或把 `convert_step_models.py` 的
`SPECS` 加一行再全量重生成）。

**把一个现有型号按实体拆成多份（如五轴调整架 K5X1 / KC5X1 → frame + cell）**：

1. `split_models.py` 在**副本**上跑，用临时 key（如 `K5X1-FRAME-NEW` / `K5X1-CELL-NEW`）把拆分条目追加进副本；
   `part` 填型号本身（`K5X1` / `KC5X1`）。
2. `repack_models.py --pack 原包 --repacked 第1步的副本 --map 映射.json --out 输出目录` 重建最终包：
   `replace` 里把 `K5X1` 的 `src` 指向 frame 那份（顶替原 key），`add` 里加 `K5X1-CELL`；
   其余条目三段字节逐字节原样搬运（不重新编码），重算 `pos/nrm/idx` 偏移，`totalTris` 重算。
3. 自检全过后才写文件；再把输出目录的 `models.json` + `models.bin` 拷回 `src/OpticalBench.Core/Assets/Thorlabs/`。

## K5X1 / KC5X1 现在是**拆分件**

K5X1 与 KC5X1 已经**不是**「一个整体网格」：现在各是两条条目——

- `K5X1` = **固定镜架 frame**（原 key 被 frame 份顶替）= 实体编号 `solids-K5X1.json` 的 `groups.frame`
- `K5X1-CELL` = **可动座 cell**（`groups.cell`）
- `KC5X1` = frame、`KC5X1-CELL` = cell（同理）

所以 `convert_step_models.py` 的 `SPECS` 里这两条（key=`K5X1` / `KC5X1`，`R=...` 两条）**如果哪天要全量
重生成，必须按拆分处理**（一个型号出 frame + cell 两条，不能再用现在 `SPECS` 里「一条 = 整个 STEP
网格」的写法直接 `emit` 成一个整体条目，否则会把 `K5X1-CELL` 丢掉并把 `K5X1` 还原成整体网格）。
本次**没有改 `SPECS` 的现有 47 条**，也**没有动** `SPECS` 里 K5X1 / KC5X1 这两条（它们仍按整体写法存在，
只作原点/旋转参数的出处）；全量重生成前要先把它们改成拆分写法（可参照 `split_models.py` 的
`groups.frame / groups.cell` 实体分组，或走上面的 `split_models.py` → `repack_models.py` 两步流程）。

- `K5X1` / `KC5X1` 的归一化参数（`app = R·(raw − origin_raw)`）：
  - K5X1：`origin_raw = (25.4, 25.4, −13.05)`，`rot_rows = [[0,1,0],[-1,0,0],[0,0,1]]`
  - KC5X1：`origin_raw = (26.99, 0, 0)`，`rot_rows = [[0,1,0],[0,0,-1],[-1,0,0]]`
  - 两者：`lin=0.24`，`ang=0.62`，`material=black`
- 实体分组结论：`solids-K5X1.json` / `solids-KC5X1.json` 的 `groups.frame` / `groups.cell`
  （K5X1 = 51 个实体：frame 27 + cell 24；KC5X1 = 57 个实体：frame 35 + cell 22）。

## repack 映射 JSON（示例）

```json
{
  "replace": [
    {"key": "K5X1",  "from": "K5X1",  "src": "K5X1-FRAME-NEW"},
    {"key": "KC5X1", "from": "KC5X1", "src": "KC5X1-FRAME-NEW"}
  ],
  "add": [
    {"key": "K5X1-CELL",  "src": "K5X1-CELL-NEW"},
    {"key": "KC5X1-CELL", "src": "KC5X1-CELL-NEW"}
  ],
  "order": ["...可选：输出 models 的 key 顺序（保留 key + 新 key 的一个排列）..."]
}
```

`replace[].from` 必须等于被顶替的既有 key；`remove`（可选）只能删原包里的 key。`order` 缺省是
「原序（顶替者在原位）+ add 追加末尾」。
