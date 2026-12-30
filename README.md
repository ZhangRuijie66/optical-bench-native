# 光学平台 · 光路仿真（WinUI 3 原生版）

3D 光具座仿真：在虚拟光学平台上摆放元件、实时光线追迹、查看理想成像。
本工程是现有网站 `D:\光学\optical-bench` 的 **WinUI 3 (C#) 原生重写**，只覆盖主平台（不含 SIM 重构面板与结构光演示平台）。

- GitHub 仓库：<https://github.com/ZhangRuijie66/optical-bench-native>

- 界面遵循 [Fluent 2](docs/设计规范.md) 设计规范 + 北大红品牌色，浅/深主题跟随系统
- 结构件使用 **Thorlabs 官方 STEP 模型**（与网站 `assets/thorlabs/` 同源，53 个模型条目 / 约 48.5 万三角形）
- 存档 JSON 与网站**双向兼容**（旧存档可直接读入）

---

## 功能

- **光束渲染（默认）**：由光线束包络生成半透明锥台管（会聚处收成一点、分束/滤光后逐段变暗、白光色散自然分色）；「光线」可作为叠加层切换
- **元件库**：激光 / 平行光 / 点光源 / 薄透镜（可加柱面）/ 平面镜 / 三棱镜 / 光阑 / 光屏 / 分束镜（板·立方）/ 偏振片 / 滤光片 / 二向色镜 / 荧光样品 / 挡光板 / 结构光栅
- **物理**：逐条光线追迹（反射 / 折射 / 全反射 / 遮挡 / 分束）+ 强度链 + 线性偏振平行输运；高斯成像链读数；光屏取景窗
- **自由装配**：光学件与结构件都是独立实体，零件库按类别分开（光学元件 / 镜架·安装座 / 支撑结构 / 紧固件），**每个零件单独摆放**——单击放到桌面空位，或从库里拖到桌面指定位置
- **零件库抽屉**：左栏按大类做成可折叠抽屉（默认只展开「光学元件」），大抽屉里再分子抽屉——镜架分「透镜座与调整架 / 透镜套管 / 笼式 / 专用夹持」，支撑结构分「底座·位移台 / 接杆支架（套筒）/ 接杆」；抽屉头部有箭头与条目数，展开状态在切换主题后保留
- **元件预览图**：每个条目是一块带 3D 缩略图的瓦片（短名 + 悬停看完整型号说明）。缩略图由 `tools/PreviewGen` 用真正的 D3D11 渲染器离屏出图（192×192、深/浅两套，随主题切换），不是手画图标
- **平台底板可改尺寸**：取消选中（Esc）后右侧属性面板底部是「平台底板」：宽 X / 深 Y 两个数值框（300–6000 mm，步进 50）加上 6 个预设（600×400 / 900×600 / 1200×800 / 1500×1000 / 1800×1200 / 2400×1200）。改完台面网格即时重建，孔阵随尺寸居中重排（四边各留半个孔距 → 压块对孔的格点同步换），光束裁剪盒、拖动 / 步进边界跟到新板边，相机自动适应整块板；尺寸随存档保存（	able），旧存档没有该字段时按 1200×800 处理。
- **项目管理 + 入口门户**：启动先到**项目门户**——列出本机项目（名字、光学件/零件数、底板尺寸、修改时间，按修改时间倒序），可「＋ 新建项目」（起名 → 建空项目并打开）、卡片上的「打开」「重命名」「删除」（带确认），以及「打开项目文件…」把存档 JSON 导入为新项目（旧的网站存档自动转零件链）。编辑器顶栏：「门户」（先自动保存当前项目再回首页）、「保存」（写回当前项目，Ctrl+S）、「导入…」（Ctrl+O）、「清空」；窗口标题显示「项目名 — 光学平台 · 光路仿真」。项目 = 一个 JSON 文件，存 我的文档\OpticalBench\Projects\<id>.json（环境变量 OPTICALBENCH_PROJECTS 可覆盖），内容与原存档兼容，多一个 project 元信息块（id / name / createdAt / modifiedAt / 计数）。
- **同轴组（一组系统）**：同高（±0.05 mm，已追迹光学件同高）的几条「支架→接杆→镜架→光学件」装配体，在属性面板「同轴组」里点「编为同轴组（N 条装配体）」→ 编组后**只能沿着光轴（笼杆）方向滑动**（拖动 / 方向键 / 属性面板 X/Y 的位移都投影到轴方向，垂直分量丢掉，不论联动开没开）；「拖动 / 步进时整组联动」是**可选开关，默认关**（只动当前这一条；勾上才整组一起沿轴平移，保持相对位置；每次打开项目重置为关 = 会话级选项）；「整组绕竖直轴转 ±5°」按钮（或 Shift+←/→ 方位步进）绕**松开锁紧螺丝的那条支架**的接杆轴线旋转 —— 支点是它的接杆轴线：它的位置不动、接杆在支架里原地自转，其它装配体（连同支架）绕它摆过去；优先选中的那条（松开时），选中的锁着就用组里其它松开的，全锁着就没有支点转不动；镜架 yaw 与光学件方位角一起转；「解散同轴组」恢复各自独立；后来加的同轴装配体会出现「把同轴的 N 条并入本组」。组号存各装配体根零件的 `axisGroup` 参数（随存档保存）；联动开关 `axisLinked` 只在本次会话有效（打开项目清掉，默认关）。高度 / 接杆插入深度本来就按同轴联动（CoaxialAxis）。
- **笼式链（笼板串杆）**：两块及以上 CP33 / LCP34 笼板**同规格、光轴共线**（朝向一致、中心横向偏移 ≤0.6 mm）时自动串成一条笼式链：4 根笼杆由整条链共用（只在第一块板画出），从第一块板穿进去、穿出最后一块板；每块板默认自带的 50.8 mm 短杆不再重复画。属性面板「笼式链」里的「笼杆伸出」（mm，0–300，步进 5）可以调杆穿出来多少：0 = 平齐，大 = 从两端伸出一截；该值存 
odExt 参数随存档保存。30 mm 与 60 mm 笼不混串；只是同高但不在一条轴上的（横向错开）不串。
- **选中高亮**：选中的元件 / 零件（以及拖动装配时的落点目标）改为**辉光**提示——渲染层把它的网格画成全分辨率掩膜 → 三轮可分离高斯模糊 → 用「模糊掩膜 − 清晰掩膜」扣出**轮廓外**的光晕，以 SelectionOutline 色加色叠回已解析画面；物体本体只带一点自发热，细节照常可见。不再画特征边红线框和台面红圈
- **装配链**：底座 → 接杆支架（套筒）→ 接杆 → 镜架 → 光学件；压块挂在套筒或底座上，螺丝挂在压块上。**把零件拖到兼容的零件上就装上去**（拖动时目标高亮），不要求顺序；属性面板另有等价的「装到 / 装进」下拉 + 按钮（键盘可达）
- **追迹口径**：光学件**装进镜架、且镜架装到接杆上之后**才参与光路追迹；没装的光学件平躺在桌面上、只画不追迹
- **光学件直接落到接杆**：拖光学件到一根还没装镜架的接杆上，会自动配一个合适的默认镜架再装上（激光 / 光源 → 光源壳体托架、透镜 → SM1/SM2 透镜套管、平面镜 / 分束镜 → KM 运动学镜架、棱镜 → 棱镜平台、光屏 / 样品 → 夹持座；与预设的旧模型转换同一套映射）。属性面板里的「装到接杆」按钮与拖放等价。拖放目标按镜架的**轴线位置**（落点）判距离——光源壳体托架的发光中心在轴线前方 44 mm，不能拿它当落点
- **调整**：接杆在支架内滑动调高度（属性面板 / PageUp·PageDown）；拖动装配体 = 整体移动；拆开用属性面板的「拆下」，Delete 删除（挂在它上面的零件留在原地）
- **压块与螺丝**：叉式压块 CF125C 从库里放下来就**自带松不脱螺丝**（挂在压块下、默认没拧入，悬在槽口上方 46 mm）。**拖动压块 = 只绕装配体轴线转动**（不会挪动整套装配体）；**拖动螺丝 = 沿腰形槽径向滑动**（槽口 27.6–57.5 mm，按到轴线的径向距离跟手）；**单击螺丝 = 拧入 / 拧出**（拧入后螺丝已锁住，先点它拧出才能再滑槽）；也仍可把库里的「松不脱螺丝」单独拖到空压块上。拧上时压块转到最近孔位、螺丝正好落在孔心（孔阵与台面画的孔是同一套格点：四边留半个孔距，1200×800 板子上是 ±12.5 + 25n），槽口够不到孔就不拧并提示；**拧出的螺丝不消失，悬在压块上方 46 mm**，再点一次落回去；已拧紧时移动装配体自动重新对孔
- **螺丝微调**：可调件上的螺丝 / 环都能在 3D 里直接拧，**每颗螺丝只管自己的那个自由度**：
  - 运动学调整架 KM100 / KM200 / KCB1：两颗调节螺丝，上面那颗调**俯仰**、对角下面那颗调**偏摆**（±4°，0.1°/格）
  - DT12XY 位移台：X 千分尺 / Y 千分尺分别平移载物面与整个装配体（±3 mm，0.05 mm/格）；RP005 旋转台：旋钮绕竖直轴微调朝向（±15°，0.1°/格）
  - SM1 套管滑环：沿光轴平移光学件调焦（±8 mm，0.05 mm/格）；LMR 锁紧环：拧紧 / 松开（锁着时不能把光学件取出来）
  - PH 接杆支架的锁紧螺丝：锁紧 / 松开接杆高度（锁着时任何改高度的操作都无效）
  - 拧法：**左键顺时针（＋）、右键或 Shift+左键逆时针（−）**，按住 0.4 秒后连续转；滚轮悬停在螺丝上滚加、下滚减。旋钮位置按官方 STEP 模型网格量出的真实调节螺丝位置摆放，带槽口，转得动看得出来。属性面板「螺丝微调」区有每颗螺丝的当前值、± 步进与「归零」
- **同轴接杆**：同一光轴上的多条接杆装配体（已追迹光学件同高 ±0.05 mm）联动——调其中一条的高度（属性面板的高度 / 插入深度、PageUp/PageDown、浮动条、键盘），同组的一起调到等高；新装到接杆上的光学件自动对齐到其余元件的共同光轴高度（众数高度）；接杆支架锁紧时那条锁死、不参与联动
- **旧模型兼容**：预设与旧存档（元件自带 mount/post/holder/stage 参数）载入时自动生成整套零件链，位姿与旧实现逐个一致；导出时把旧结构件字段只读叠加到导出副本上（不改活场景），网站版仍能读
- **交互**：浮动控制条（**只在选中元件时出现**的六自由度面板，Shift 精调、长按连续；未选中不再显示「选中」胶囊）、拖拽（25 mm 吸附 / Shift 锁轴 / 台面边界钳制）、键盘微调、Esc 取消、Delete 删除；选中的光学件 / 零件在右侧属性面板顶部都有「删除」按钮（不必回左侧列表），光学件另有「从镜架取出」/ 零件另有「拆下」
- **视角**：抓着场景转（左键空白旋转 / 右键·中键平移 / 滚轮以光标为中心缩放）+ 等轴测/俯视/正视/侧视/适应按钮 + 双击适应 + Ctrl+方向键 15° 步进
- **预设**：成像 / 望远 / 色散 / 偏振 / 显微（宽场荧光）；**存档/读档**与网站 JSON 互通
- **主题**：跟随系统 / 浅色 / 深色，切换即时生效

---

## 快速开始

```powershell
# 构建
& "$env:USERPROFILE\.dotnet\dotnet.exe" build OpticalBench.slnx -c Debug

# 运行（Unpackaged，直接起 exe）
Start-Process "src\OpticalBench.App\bin\Debug\net10.0-windows10.0.26100.0\win-x64\OpticalBench.App.exe"

# 发布免安装便携版（self-contained，无需 .NET 运行时与 Windows App SDK 框架包）
powershell -ExecutionPolicy Bypass -File tools\publish.ps1
#   加 -Zip 打包 zip；加 -CreateShortcut 建桌面快捷方式
```

> 本机 .NET SDK 10 装在 `%USERPROFILE%\.dotnet`（系统 PATH 里的 `dotnet` 只有运行时）。
> Windows App SDK 自包含已写在 `OpticalBench.App.csproj`（仅 Release）——不能作为命令行全局属性传，
> 否则会被引用的类库 `OpticalBench.Render` 继承而报错。

---

## 更新模块

- 门户页有「检查更新」按钮（每次进门户也会静默查一次 GitHub Releases 的 latest；有新版时按钮就变成「发现新版本 vX.Y.Z，点此更新」）。
- 比较语义化版本（`OpticalBench.Core.Updates.AppVersion.Current` 对 release 的 `tag_name`）；新版本弹更新说明，点「下载并更新」→ 下载 `OpticalBench-win-x64-*.zip` 到 `%LOCALAPPDATA%\OpticalBench\updates` → **App 内先用该 release 资产自带的 `digest` 做 SHA-256 fail-closed 校验**（缺 digest / 校验失败 / 格式不对一律停止更新并提示）→ 把与 App 同级的单文件更新器 `OpticalBench.Updater.exe` 复制到临时目录并按契约启动（`--zip --target --digest --restart --wait-pid --log`）→ 本进程退出（置 `App.SuppressClosePrompt`，不弹未保存确认）→ 更新器自行校验、解压（防路径穿越）、覆盖安装目录（失败回滚）并重启 App。开发构建（`bin\` 下）只下载不覆盖；**找不到更新器时只提示「请到发布页手动下载安装」，不替换任何文件**（v1.0.0 的包因此拿不到自动更新，见下节）。
- 发版（CI 唯一路径）：改 `AppVersion.Current`（与 csproj 的 `<Version>`）、写 `docs/release-notes/v<版本>.md` → 提交并推送 `main` → 打 tag 并推送：`git tag -a v1.8.0 -m "v1.8.0"` 与 `git push origin v1.8.0`。
  CI 的 `verify` 先跑构建 / 全部测试 / token 与生成物同步校验，`release` 再校验「tag 指向的提交在 main 上」，
  通过后由 `tools/release.ps1 -SkipPush` 构建便携包并上传 GitHub Release（自动成为 latest）。
  不要在本地直接跑 `tools\release.ps1` 发版——它会与 CI 的发版作业重复创建 Release。

---

## 从 v1.0.0 升级

v1.0.0 的安装包里**没有** `OpticalBench.Updater.exe`，而 v1.0.1 的自动更新必须先有这个更新器——找不到时只会提示「找不到更新器…请到发布页手动下载安装」，不会替换任何文件；v1.0.0 自带的旧更新路径又是无 SHA-256 校验、无备份、无回滚的直接覆盖。因此 **v1.0.0 存量用户拿不到任何自动修复，必须手动下载 v1.0.1 安装包覆盖重装**（项目文件在 `我的文档\OpticalBench\Projects`，重装不动它们）。

重装步骤、版本确认方法、常见疑问与已知限制见 **[docs/升级说明_v1.0.0用户到v1.0.1.md](docs/升级说明_v1.0.0用户到v1.0.1.md)**。

---

## 目录结构

```
OpticalBench.slnx
├─ src/
│  ├─ OpticalBench.Core/            纯 CPU，无 UI 依赖（net10.0）
│  │  ├─ Model/                     元件模型、零件（Part）、参数包、参数 schema、位姿基向量
│  │  ├─ Tracing/                   几何光线追迹引擎（队列 + 分束 + 强度链 + 偏振）
│  │  ├─ Assembly/                  装配规则、装配解析器、压块/螺丝状态机、旧模型转换
│  │  ├─ Geometry/                  元件网格、零件网格、场景几何构建
│  │  ├─ Catalog/                   Thorlabs 型号库、零件库与分类、镜架装夹规格、官方模型加载器
│  │  ├─ Patterns/                  荧光样品图案与结构光栅贴图
│  │  ├─ Presets/                   5 个预设（presets.json + PresetLibrary）
│  │  ├─ Projects/                项目库 ProjectStore（项目列表 / 新建 / 打开 / 保存 / 改名 / 删除）
│  │  ├─ Serialization/             存档 JSON 读写（与网站兼容）
│  │  ├─ Render/                    渲染输入契约（MeshPart / RaySegment / RenderScene / CameraState）
│  │  ├─ Theme/                     3D 场景配色（由 token 生成器产出）
│  │  └─ Assets/Thorlabs/           官方模型包（models.json + models.bin，嵌入资源）
│  ├─ OpticalBench.Render/          D3D11 渲染层（Vortice + SwapChainPanel 宿主 + 离屏渲染）
│  └─ OpticalBench.App/             WinUI 3 界面（XAML + 视图模型 + 主题资源）
│     └─ Assets/previews/           元件预览缩略图（<型号>.dark.png / <型号>.light.png，共 120 张）
├─ tests/
│  ├─ OpticalBench.Core.Tests/      xUnit：模型 / 存档 / 预设 / 物理引擎 / 更新日志
│  └─ OpticalBench.Updater.Tests/   xUnit：更新器命令行解析 / 磁盘预检 / 替换回滚 / 崩溃恢复
├─ tools/
│  ├─ build_tokens.py               设计 token 单一可信源 → tokens.json / Tokens.g.xaml / ScenePalette.g.cs
│  ├─ make_icon.py                  应用图标生成
│  ├─ PreviewGen/                   元件预览图生成器（离屏渲染，逐条目出 PNG）
│  └─ publish.ps1                   便携版发布
└─ docs/
   ├─ 设计规范.md                    界面规范（来源、token、组件、无障碍）
   ├─ 网站功能与数据契约.md          网站行为与数据契约（快照，第 8 节已过时）
   ├─ 网站变更与勘误_20261217.md     网站变更、勘误与口径裁决
   └─ tokens.json                   机器可读 token
```

---

## 核心 API 速览

```csharp
// 场景与预设
var scene = PresetLibrary.Load("preset-scope");        // 5 个预设：成像/望远/色散/偏振/显微
var json  = SceneJson.Save(scene);                     // 与网站格式一致
var back  = SceneJson.Load(json);                      // 保留 schema 未声明字段（如激光 numRays）

// 追迹
var patterns = PatternBinder.Build(scene);             // 荧光图案 / 光栅贴图
var trace = RayTracer.Trace(scene, new TraceOptions { MaxSegments = 48, Patterns = patterns });
// trace.Rays / ScreenHits / Blocked / ElemHits / RayIntensities

// 几何 → 渲染
var resolved = AssemblyResolver.Resolve(scene);           // 零件树 → 世界位姿 + 追迹子场景
var trace = RayTracer.Trace(resolved.TraceScene, ...);     // 只有装到接杆上的光学件
var render = SceneGeometry.Build(scene, new GeometryOptions {
    Resolved = resolved, SelectedId = id, IsDark = isDark, HitSides = trace.ElemHits });
SceneGeometry.AppendRays(render, trace.Rays);

// 自由装配
var holder = PartLibrary.Create("PH100", scene);           // 零件库条目（分类见 PartLibrary.Catalog）
var post   = PartLibrary.Create("TR100", scene);
AssemblyRules.Attach(post, holder);                        // 接杆插进套筒
var target = AssemblyResolver.FindAttachTargetForPart(scene, resolved, post.Id, dropWorld);

// 渲染
host.SetScene(render, camera);                          // RendererHost（SwapChainPanel）
host.IsDark = isDark; host.Invalidate();
var hit = renderer.Pick(render, camera, ndcX, ndcY);   // 拾取元件 id
```

---

## 验证

```powershell
# 单元测试（模型 / 存档 / 预设 / 物理引擎）
& "$env:USERPROFILE\.dotnet\dotnet.exe" test tests\OpticalBench.Core.Tests\OpticalBench.Core.Tests.csproj -c Debug

# 设计 token 与对比度（42 项 WCAG 2.2 AA 校验，任一不达标退出码 1）
python tools\build_tokens.py --check

# 界面与交互（WinApp CLI，UIA 截图 / 控件树 / 操作）
& "$env:USERPROFILE\tools\winappcli\winapp.exe" ui screenshot -a <pid> -o shot.png
& "$env:USERPROFILE\tools\winappcli\winapp.exe" ui inspect  -a <pid>
```

物理引擎测试移植自网站 `tests/optics.test.mjs` 的编号 1–22（SIM 重构相关用例 23–24 等不在本次范围）。

自由装配层另有 `AssemblyPartsTests`（旧模型转换前后位姿一致、装到接杆上才追迹、装配规则与占位、
接杆滑动范围、压块/螺丝状态机、螺丝落点精确在孔阵上、拧出后悬浮不消失、拖放目标搜索、存档往返），
当前合计 533 项全通过（含 v1.13.0 新增的 `SimModesTests` 6 项：线性 / 饱和响应谐波系数、饱和 mMax=2 的 5 相位 15 帧、散粒噪声确定性与改变结果、3I 七帧还原超截止频率、OS-SIM 压掉远处背景、1D z-SIM 还原超截止轴向频率；v1.12.0 新增的 `SimReconstructTests` 9 项：FFT 往返、OTF 单调衰减、宽场压掉超截止条纹、SIM 还原超截止频率（幅度 > 10× 宽场）、低频物体近似无损还原、深度 0 退化为宽场、9 帧 3×3、确定性、合成分辨率靶上 SIM 与宽场的条纹幅度对比；v1.11.0 新增的 `OfficialModelsValidationTests` 8 项：最小合法包解码、binSha256 匹配与不匹配、偏移越界带条目名、uint16 索引超顶点上限、totalTris 不一致、bbox 最值颠倒、成品包 53 条且 binSha256 与 totalTris 对得上；v1.10.0 新增的 `BomExportTests` 6 项：BOM 归并计数与排序、未知型号保留原名、空场景无行、CSV 表头与逗号引号转义、预设转换后行计数与场景总数一致；v1.8.1 新增的 `Recovery_MissingBackup_ReportsFailureAndKeepsJournal` 1 项（备份缺失时恢复必须报失败并保留 journal）；v1.8.0 新增的更新器测试 12 项 `UpdaterTests`（命令行解析、磁盘空间预检、替换成功与备份范围、目标被占用时回滚并清理临时文件、只读目标干净中止、journal 崩溃恢复、越界备份目录拒绝、只保留最近一份备份）与 `UpdateJournalTests` 3 项（applying 可读 / 删除后消失、损坏日志视为无、非 applying 不算未完成）；v1.7.0 新增的 `TraceCacheTests` 20 项：追迹缓存按输入签名命中 / Clear 失效，位姿、参数、顺序、可见性、`TraceOptions` 与贴图内容任一变化即未命中，命中结果与直算一致；v1.6.0 新增的 `ReviewFixesV160Tests` 13 项：A13 跨种类换型号 Core 守卫、A14 同族换型号保留同义调节量、D9 未装镜架导出 `mount=none`、D10 死代码清理；v1.5.0 新增的 `ReviewFixesV150Tests` 12 项：A7 只读存档签名不改场景、A10 同一输入会话合并回写不增步数、A11 保存点随分支 / 容量维护与撤销还原不被对孔改写、B8 可动座随背光侧翻转、B9 五轴 Y 偏移计入高度口径、B10 换型号守卫与参数清理、B11 可动座 `#cell` 不是调节角色；以及 v1.4.0 新增的 `SceneHistoryTests` 撤销/重做快照栈、`CoaxialGroupRotationDriftTests` 整组旋转漂移、`SaveSignatureDirtyTests` 存档签名脏判定、`NewMountsTests` 新镜架接线、`CubeInsertTests` / `CubeInsertRemovalTests` 插片装配、`FiveAxisKnobTests` 五轴旋钮、`FiveAxisZTests` 五轴 Z 平移、`FiveAxisXYTests` 五轴 X/Y 平移与可动座、`TracingGuardTests` 追迹截断标志与 NaN 守卫、`GeometryCacheTests` 几何 memo 缓存、`RemovePartTests` 删除零件回填坐标、`UpdateTests` 更新包完整性校验与安全解压、`ProjectStoreTests` / `SceneJsonTests` 存档原子写与读档降级；`AdjustmentTests`：每颗螺丝各动各的自由度、量程与反向步进、追迹位姿跟随、位移台/旋转台、滑环调焦、锁紧与锁环、同轴联动/不误拖/对齐共同光轴、螺丝角色标签；`AutoMountTests`：光源壳体托架按轴线判距离、拖到空接杆自动配镜架并追迹、已有镜架的接杆不重复配、16 种库条目都有装得下自己的默认镜架、自动配架后对齐共同光轴；`TableSizeTests`：底板尺寸钳制、存档往返/旧档默认、几何层读 Scene.Table、孔阵随尺寸变化、大底板才够得到的孔位能拧入、光束裁剪盒随底板放大；`ProjectStoreTests`：空目录/新建/带件计数/往返不改散件、保存刷新时间与计数、改名、删除、损坏文件跳过与按修改时间排序、目录里的原始存档当项目、id 防穿越、新格式带 table 不被当旧档转换、打开不存在项目报错；`CoaxialSystemTests`：同轴的装配体自动认成同伴、不同高就不算、编组打标 / 解散 / 并入、组号存档往返、联动开关默认关且随存档；编组后位移只保留沿轴分量（AlongAxis 投影）、整组绕竖直轴旋转 90° 位置与 yaw 一起转、接杆支架锁着时转不动；笼板同轴成链、横向偏了 / 规格不同不成链、共享长杆只由第一块画、笼杆伸出量调大调小几何跟着变）。

## 重新生成元件预览图

新增 / 改动了库里的条目或改了模型外观后，重跑一次生成器（在 `optical-bench-native` 目录下）：

```powershell
& "$env:USERPROFILE\.dotnet\dotnet.exe" run --project tools\PreviewGen -c Release
# 产物写到 src\OpticalBench.App\Assets\previews\<型号>.dark.png 与 <型号>.light.png
# 可选：末尾加 "-- <输出目录>" 改输出位置
```

生成器对每个条目单独建一个迷你场景：光学件竖直摆正、正对相机；结构件按单独摆在桌面上的姿态出图（接杆挂到不可见套筒上让它竖起来），台面缩到几乎看不见，相机按包围球自动取景。测试 `PreviewFiles_ExistForEveryLibraryItem_BothThemes` 会检查库里每个条目都有深浅两张图，漏生成会报错。

---

## 与网站的关系

| 项目 | 说明 |
|---|---|
| 物理口径 | 逐条移植 `js/optics.js`（队列+分束、强度链、偏振平行输运、棱镜 Cauchy 色散、二向色 tanh、荧光各向同性发射、结构光栅条纹/六角、高斯成像链），测试数值与网站基线一致 |
| 结构件 | 复用网站 `assets/thorlabs/` 官方 STEP 模型包；型号库按网站 2026-12-17 提交后的 `catalog.js`（TR 接杆、CP33、KM100/KM200、PB1/DT12XY/RP005） |
| 存档 | JSON 字段名与网站一致；未声明字段按标量原样保留 |
| 不移植 | SIM 重构面板、`sim-demo.html`、`js/sim*.js`（非线性 / 3I / OS-SIM / 轴向 z / 光子噪声） |
| 显微预设 | 按**宽场**交付（结构光栅 `depth=0`，元件保留，可自行调回 1 看莫尔条纹） |

---

## 已知限制

- 几何光学仿真：薄透镜为理想相位面模型，不含像差、衍射与波动光学
- 立方分束镜只在对角分束面分裂光线，忽略立方玻璃入/出射面的折射平移
- 偏振为标量近似（平行输运 + 马吕斯定律），不含菲涅耳 s/p 分束比差异
- 3D 视口的光屏不绘制光斑，光斑在「光屏取景窗」中查看
- 等轴测机位下压块会挡住螺丝（官方模型几何固有），要点螺丝需切到俯视或 yaw≈135
- 荧光样品改 `emWL` 后的颜色跟随与光源波长走同一条代码路径，但未单独做 UI 实测
- 结构件在深色主题下比网站略亮（保留了边缘光以读出倒角/螺纹细节）
- 拖动装配体移动的是根零件；要把其中某个零件单独拿出来，用属性面板的「拆下」（拖拽不做拆解，避免误拆）
- 旧存档里 `mount = "none"` 的元件转换后变成「还没装上镜架」的光学件，按新口径不参与追迹，需要手动装到接杆上
- 从零件库抽屉**拖出元件**到视口：靠 `AddHandler(PointerPressedEvent, …, handledEventsToo: true)` + 按下时 `CapturePointer`（Button 的类处理会吞掉普通 `PointerPressed +=`，踩过这个坑），已用真实鼠标事件实测 press → drag → drop；装配时的「零件拖到零件上」、压块旋转 / 螺丝滑槽的拖拽仍只做了逻辑层测试，未做自动化 UI 实测
