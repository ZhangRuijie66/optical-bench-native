using Vortice.D3DCompiler;

namespace OpticalBench.Render;

/// <summary>
/// 渲染层 HLSL 源码与运行时编译缓存（vs_5_0 / ps_5_0）。
/// <para>
/// 颜色纪律：着色器内不出现任何配色常量。视口背景、台面顶色/侧边/孔色、选中色全部来自
/// <c>FrameCB</c>（由 C# 侧从 <c>ScenePalette</c> 取值）；网格基色来自 <c>MeshCB</c>
/// （由 <c>MaterialSpec.BaseColor</c> 传入）。着色器里的 <c>kLight</c> 仅表示单位光强（消色差），
/// 光照方向是几何量。
/// </para>
/// </summary>
internal static class ShaderLibrary
{
    private const string FileName = "OpticalBenchShaders.hlsl";

    private const string Source = """
// ============================================================================
// 光学平台 · D3D11 渲染着色器（vs_5_0 / ps_5_0）
// 所有颜色都在线性空间参与光照与混合，由 sRGB 渲染目标视图完成编码输出。
// ============================================================================

// ---- 帧常量（b0）：相机、视口、主题色、台面参数 ----
cbuffer FrameCB : register(b0)
{
    row_major float4x4 gViewProj;   // 世界 → 裁剪
    float4 gCameraPos;              // xyz = 相机位置（世界），w = 宽高比
    float4 gViewport;               // xy = 像素尺寸，z = dpr，w = 保留
    float4 gBackground;             // 线性视口背景色（ViewportBackground）
    float4 gRayParams;              // x = 光线宽 px，y = 选中线宽 px，z = 深色标志，w = 保留
    float4 gSelectionColor;         // 线性选中色（SelectionOutline）
    float4 gTableInfo;              // x = 半宽 X，y = 半深 Y，z = 孔距，w = 孔径（mm）
    float4 gTableTop;               // 线性台面顶色（TableTop）
    float4 gTableEdge;              // 线性台面侧边色（TableEdge）
    float4 gTableHole;              // 线性安装孔色（TableHole）
    float4 gGlowParams;             // x = 模糊一步 u 步长，y = 模糊一步 v 步长，z = 合成强度，w = 保留
    float4 gGlowColor;              // 线性辉光色（SelectionOutline）
};

// ---- 逐网格常量（b1） ----
cbuffer MeshCB : register(b1)
{
    float4 gBaseColor;              // rgb = 线性基色，a = 不透明度
    float4 gMaterial;               // x = MaterialKind（台面顶面/侧边用 100/101 编码，避开枚举值），y = 不透明度，z = 粗糙度，w = 金属度
    float4 gExtra;                  // x = 自发光强度，y = 是否采样灰度贴图（0/1）
    float4 gMeshPad;
};

// 可选的灰度图案贴图（仅 Screen / Matte / Glass 等需要图案的部件绑定；无贴图时由 gExtra.y 关闭采样）
Texture2D<float> gPatternTex : register(t0);
SamplerState gPatternSampler : register(s0);
Texture2D<float4> gBlitTex : register(t1);
SamplerState gBlitSampler : register(s1);
Texture2D<float4> gGlowTex : register(t2);
SamplerState gGlowSampler : register(s2);

// 单位光强（消色差，仅表示“白光的量”，不是配色）。配色全部来自上面的常量缓冲。
static const float3 kLight = float3(1.0, 1.0, 1.0);

// 材质种类编码（与 OpticalBench.Core.Render.MaterialKind 一致；台面程序化几何另用 100/101）
static const int kMaterialMatte = 0;
static const int kMaterialEmissive = 7;
static const int kMaterialBeam = 8;
static const int kTableTopKind = 100;
static const int kTableEdgeKind = 101;

// 三盏方向光（从表面指向光源，已归一化）。只描述方向。
static const float3 kL1 = float3(-0.421, -0.521, 0.742);   // 主光：左前上方
static const float3 kL2 = float3(0.868, -0.258, 0.422);    // 补光：右前侧
static const float3 kL3 = float3(0.185, 0.824, 0.535);     // 轮廓光：后上方

// ============================================================================
// 1. 背景：全屏三角形 + 以 ViewportBackground 为基色的竖向/径向渐变
// ============================================================================
struct BackdropOut
{
    float4 pos : SV_Position;
    float2 uv : TEXCOORD0;
};

BackdropOut BackdropVS(uint vid : SV_VertexID)
{
    // 覆盖全屏的大三角形：(0,0) (2,0) (0,2)
    float2 p = float2((vid << 1) & 2, vid & 2);
    BackdropOut o;
    o.pos = float4(p.x * 2.0 - 1.0, 1.0 - p.y * 2.0, 0.0, 1.0);
    o.uv = p;
    return o;
}

float4 BackdropPS(BackdropOut i) : SV_Target
{
    float2 uv = i.uv;                                   // 0..1，y 向下
    float aspect = gViewport.x / max(gViewport.y, 1.0);
    float2 c = uv - float2(0.5, 0.40);
    c.x *= aspect;
    float radial = saturate(1.0 - length(c) * 1.15);

    // 只对基色做乘性明度变化：顶部略亮、底部略暗，中心偏上有一团很淡的径向提亮
    float gain = lerp(1.055, 0.930, saturate(uv.y)) + 0.055 * radial * radial;
    float3 lin = gBackground.rgb * gain;
    return float4(saturate(lin), 1.0);
}

// ============================================================================
// 2. 网格：不透明 / 透明 / 台面（程序化孔阵）
// ============================================================================
struct MeshVSIn
{
    float3 pos : POSITION;
    float3 nrm : NORMAL;
    float2 uv : TEXCOORD0;
};

struct MeshVSOut
{
    float4 pos : SV_Position;
    float3 worldPos : TEXCOORD0;
    float3 nrm : TEXCOORD1;
    float2 uv : TEXCOORD2;
};

MeshVSOut MeshVS(MeshVSIn v)
{
    MeshVSOut o;
    o.pos = mul(float4(v.pos, 1.0), gViewProj);
    o.worldPos = v.pos;
    o.nrm = v.nrm;
    o.uv = v.uv;
    return o;
}

// 哑光：半球环境光 + 三方向 Lambert + 极弱高光
float3 ShadeMatte(float3 albedo, float3 N, float3 V)
{
    float n1 = saturate(dot(N, kL1));
    float n2 = saturate(dot(N, kL2));
    float n3 = saturate(dot(N, kL3));
    float hemi = 0.5 + 0.5 * N.z;
    float3 c = albedo * (0.23 + 0.17 * hemi + 0.56 * n1 + 0.17 * n2 + 0.06 * n3);
    float spec = pow(saturate(dot(N, normalize(kL1 + V))), 40.0);
    c += spec * 0.035;
    return c;
}

// 金属/涂层的反射环境近似：只用基色做上下明度渐变，不引入额外色相
float3 MetalEnv(float3 albedo, float3 R, float lo, float hi)
{
    float up = saturate(R.z * 0.5 + 0.5);
    return albedo * lerp(lo, hi, up * up);
}

float4 MeshPS(MeshVSOut i) : SV_Target
{
    int kind = (int)(gMaterial.x + 0.5);
    float3 albedo = gBaseColor.rgb;
    float opacity = saturate(gMaterial.y);
    float roughness = saturate(gMaterial.z);

    float3 N = normalize(i.nrm);
    float3 V = normalize(gCameraPos.xyz - i.worldPos);

    // ---- 光束体积：不受光（unlit），颜色只取材质基色。 ----
    // 透明度 = 不透明度 × saturate(dot(N, V))^1.5：正对视线处最亮，掠射/轮廓边缘渐隐，
    // 看起来是发光体积而不是硬塑料管。输出预乘 alpha（rgb 已乘 alpha），由混合状态决定合成方式：
    // 深色主题 One/One 加法叠加；浅色主题 One/InverseSourceAlpha 预乘普通混合。
    // 本分支先于贴图采样与光照，光束不采样图案贴图、不参与任何光照/高光计算。
    if (kind == kMaterialBeam)
    {
        float facing = saturate(dot(N, V));
        float beamAlpha = opacity * pow(facing, 1.5);
        return float4(albedo * beamAlpha, beamAlpha);
    }

    // 灰度贴图（荧光样品图案 / 结构光栅）与材质基色相乘作为 albedo；贴图样本本身就是亮度，不再做色彩空间变换
    if (kind < kMaterialBeam && gExtra.y > 0.5)
    {
        float mask = gPatternTex.SampleLevel(gPatternSampler, i.uv, 0.0);
        albedo *= saturate(mask);
    }

    // ---- 台面：顶面按世界坐标程序化画孔阵；侧边/倒角是普通哑光 ----
    if (kind == kTableTopKind)
    {
        float3 top = ShadeMatte(gTableTop.rgb, N, V);

        float pitch = max(gTableInfo.z, 0.001);
        float holeR = max(gTableInfo.w * 0.5, 0.01);
        float sizeX = gTableInfo.x * 2.0;
        float sizeY = gTableInfo.y * 2.0;
        float nx = max(1.0, floor(sizeX / pitch + 0.0001));
        float ny = max(1.0, floor(sizeY / pitch + 0.0001));

        float2 p = i.worldPos.xy;
        float2 gridHalf = float2(nx - 1.0, ny - 1.0) * 0.5;
        float2 k = round(p / pitch + gridHalf);
        float2 center = (k - gridHalf) * pitch;
        float2 dv = p - center;
        float r = length(dv);
        float d = r - holeR;

        // 屏幕空间导数抗锯齿：孔边缘 1 px 左右平滑过渡
        float aa = max(fwidth(r), 1e-4) * 0.70;
        float hole = 1.0 - smoothstep(-aa, aa, d);

        // 孔内壁：中心暗、靠边略亮，并随方向光有一点点朝向差
        float2 radialDir = r > 1e-4 ? dv / r : float2(0.0, 0.0);
        float rt = saturate(r / holeR);
        float wall = 0.62 + 0.34 * rt + 0.18 * saturate(dot(radialDir, float2(-0.629, -0.778))) * rt;
        float3 holeCol = gTableHole.rgb * wall;

        // 孔口倒角：外沿一圈很窄的提亮
        float rimW = max(aa * 1.5, 0.35);
        float dc = max(d, 0.0);
        float rim = exp(-(dc * dc) / (rimW * rimW));
        top = lerp(top, saturate(top * 1.46), rim * 0.62);

        return float4(saturate(lerp(top, holeCol, hole)), 1.0);
    }

    if (kind == kTableEdgeKind)
    {
        return float4(saturate(ShadeMatte(gTableEdge.rgb, N, V)), 1.0);
    }

    float NoV = saturate(dot(N, V));
    float fres5 = pow(1.0 - NoV, 5.0);
    float n1 = saturate(dot(N, kL1));
    float n2 = saturate(dot(N, kL2));
    float n3 = saturate(dot(N, kL3));
    float3 H1 = normalize(kL1 + V);
    float3 H2 = normalize(kL2 + V);
    float3 R = reflect(-V, N);

    float3 col = float3(0.0, 0.0, 0.0);
    float alpha = 1.0;

    if (kind == kMaterialMatte)
    {
        // 哑光
        col = ShadeMatte(albedo, N, V);
    }
    else if (kind == 1)
    {
        // 阳极氧化：深色主体 + 缎面高光 + 轮廓光 + 掠射角边缘光（rim/fresnel），
        // 让倒角、螺纹、旋钮等细节在浅色与深色主题下都能读出来
        float sp1 = pow(saturate(dot(N, H1)), lerp(64.0, 14.0, roughness));
        float sp2 = pow(saturate(dot(N, H2)), 12.0);
        float spRim = pow(saturate(dot(N, kL3)), 3.0);
        float fres = pow(1.0 - NoV, 3.0);
        float3 specTint = lerp(kLight, albedo * 2.4, 0.42);
        float3 rimTint = lerp(albedo, kLight, 0.34);
        col = albedo * (0.22 + 0.50 * n1 + 0.20 * n2 + 0.12 * n3 + 0.14 * (0.5 + 0.5 * N.z));
        // 掠射角高光与边缘光要克制：宽瓣（pow 3）在圆柱面上覆盖面积大，
        // 权重过高会把深色阳极氧化件整体抬成中灰（深色主题下尤其明显）。
        col += specTint * (0.62 * sp1 + 0.14 * sp2 + 0.08 * spRim);
        col += rimTint * fres * 0.36;
    }
    else if (kind == 2)
    {
        // 不锈钢：金属环境反射 + 锐利高光
        float sp1 = pow(saturate(dot(N, H1)), lerp(160.0, 24.0, roughness));
        float sp2 = pow(saturate(dot(N, H2)), 36.0);
        float3 env = MetalEnv(albedo, R, 0.30, 1.08);
        col = env * 0.78 + albedo * 0.20 * n1;
        col += lerp(albedo, kLight, 0.55) * (0.95 * sp1 + 0.22 * sp2);
    }
    else if (kind == 3)
    {
        // 黄铜：暖色金属，高光更宽
        float sp1 = pow(saturate(dot(N, H1)), lerp(90.0, 18.0, roughness));
        float sp2 = pow(saturate(dot(N, H2)), 22.0);
        float3 env = MetalEnv(albedo, R, 0.26, 1.02);
        col = env * 0.80 + albedo * (0.26 * n1 + 0.10 * n2);
        col += lerp(albedo, kLight, 0.35) * (0.85 * sp1 + 0.22 * sp2);
    }
    else if (kind == 4)
    {
        // 光学玻璃：菲涅耳边缘 + 锐/宽两级高光；透明度随掠射角增大
        float F = 0.04 + 0.96 * fres5;
        float sp1 = pow(saturate(dot(N, H1)), 180.0);
        float sp2 = pow(saturate(dot(N, H2)), 22.0);
        float up = saturate(R.z * 0.5 + 0.5);
        float env = lerp(0.20, 0.90, up);
        // 体色：环境透射 + 三方向漫射（让浅色主题下也能读出玻璃的蓝色体色）
        col = albedo * (0.34 * env + 0.46 * n1 + 0.20 * n2 + 0.10 * n3);
        // 菲涅耳反射：掠射角处更亮、更不透明
        col += albedo * F * 1.35 + kLight * F * 0.10;
        col += kLight * (0.90 * sp1 + 0.14 * sp2);
        alpha = saturate(opacity * 1.15 + 0.08 + 0.62 * F);
    }
    else if (kind == 5)
    {
        // 反射镜：强镜面反射 + 随位置变化的斜向柔光带，随视角变化明显
        float up = saturate(R.z * 0.5 + 0.5);
        float band = 0.5 + 0.5 * cos((R.x + R.y * 0.65) * 3.4 + 0.8 + i.worldPos.x * 0.045 + i.worldPos.z * 0.030);
        float env = lerp(0.20, 1.35, smoothstep(0.0, 1.0, up)) * (0.62 + 0.45 * band);
        float sp1 = pow(saturate(dot(N, H1)), 260.0);
        float sp2 = pow(saturate(dot(N, H2)), 48.0);
        col = albedo * env * 0.95;
        col += lerp(albedo, kLight, 0.70) * (1.35 * sp1 + 0.32 * sp2);
        col += albedo * fres5 * 0.55;
        col += albedo * 0.10 * n1;
    }
    else if (kind == 6)
    {
        // 光屏：高漫反射的亮面，带一点柔和高光
        col = albedo * (0.84 + 0.20 * n1 + 0.06 * n2);
        col += kLight * 0.05 * pow(saturate(dot(N, H1)), 64.0);
    }
    else
    {
        // 自发光：不受光照影响，随强度整体提亮
        float glow = gExtra.x;
        col = albedo * (1.05 + 1.90 * glow) * (0.92 + 0.08 * NoV);
    }

    return float4(saturate(col), alpha);
}

// ============================================================================
// 3. 屏幕空间粗线：光线 / 选中线框 / 台面光环
//    顶点着色器把线段展开成世界空间等宽的四边形；像素着色器写回精确深度。
// ============================================================================
struct LineVSIn
{
    float3 a : POSITION;        // 线段起点（世界）
    float3 b : TEXCOORD0;       // 线段终点（世界）
    float4 color : TEXCOORD1;   // 线性空间、预乘 alpha
    float4 corner : TEXCOORD2;  // x = 侧边 ±1，y = 沿线参数 0/1，z = 半线宽（px），w = 柔光晕标志
};

struct LineVSOut
{
    float4 pos : SV_Position;
    float4 color : COLOR0;
    float4 clipA : TEXCOORD0;   // 裁剪后的齐次端点
    float4 clipB : TEXCOORD1;
    float t : TEXCOORD2;        // 沿线参数（透视校正插值）
    float4 edge : TEXCOORD3;    // x = 半线宽 px，y = 到中心线的有符号像素距离，z = 柔光晕标志
};

LineVSOut LineVS(LineVSIn v)
{
    LineVSOut o;
    float4 ca = mul(float4(v.a, 1.0), gViewProj);
    float4 cb = mul(float4(v.b, 1.0), gViewProj);

    // 齐次近裁剪：保留 z >= eps 且 w >= eps 的参数区间 [ta, tb]
    float ta = 0.0;
    float tb = 1.0;
    float dz = cb.z - ca.z;
    if (abs(dz) > 1e-9)
    {
        float tz = (1e-4 - ca.z) / dz;
        if (dz > 0.0) ta = max(ta, tz); else tb = min(tb, tz);
    }
    else if (ca.z < 1e-4)
    {
        ta = 1.0; tb = 0.0;
    }
    float dw = cb.w - ca.w;
    if (abs(dw) > 1e-9)
    {
        float tw = (1e-4 - ca.w) / dw;
        if (dw > 0.0) ta = max(ta, tw); else tb = min(tb, tw);
    }
    else if (ca.w < 1e-4)
    {
        ta = 1.0; tb = 0.0;
    }

    float4 A = lerp(ca, cb, ta);
    float4 B = lerp(ca, cb, tb);
    if (tb <= ta || A.w <= 0.0 || B.w <= 0.0)
    {
        // 整段在裁剪面之后：退化到裁剪空间外
        A = float4(0.0, 0.0, -10.0, 1.0);
        B = A;
    }

    // 透视除法 → NDC → 像素坐标（y 向下）
    float2 vpHalf = gViewport.xy * 0.5;
    float2 pa = (A.xy / A.w) * vpHalf;
    float2 pb = (B.xy / B.w) * vpHalf;
    pa.y = -pa.y;
    pb.y = -pb.y;

    float2 d = pb - pa;
    float len = length(d);
    float2 dir = len > 1e-4 ? d / len : float2(1.0, 0.0);
    float2 nrm = float2(-dir.y, dir.x);

    float2 pc = lerp(pa, pb, v.corner.y) + nrm * (v.corner.x * v.corner.z);
    float2 ndc = float2(pc.x / vpHalf.x, -pc.y / vpHalf.y);
    float w = lerp(A.w, B.w, v.corner.y);
    float z = lerp(A.z, B.z, v.corner.y);

    o.pos = float4(ndc * w, z, w);
    o.color = v.color;
    o.clipA = A;
    o.clipB = B;
    o.t = lerp(ta, tb, v.corner.y);
    o.edge = float4(v.corner.z, v.corner.x * v.corner.z, v.corner.w, 0.0);
    return o;
}

struct LinePSOut
{
    float4 color : SV_Target;
    float depth : SV_Depth;
};

LinePSOut LinePS(LineVSOut i)
{
    LinePSOut o;
    float cov;
    if (i.edge.z > 0.5)
    {
        // 柔光晕：从中心到边缘按平方衰减，形成柔和的光束外晕
        float t = saturate(1.0 - abs(i.edge.y) / max(i.edge.x, 1e-4));
        cov = t * t;
    }
    else
    {
        // 实线：解析抗锯齿，到中心线的距离在半个线宽处平滑衰减（再叠加 MSAA 的几何覆盖率）
        cov = saturate(i.edge.x + 0.5 - abs(i.edge.y));
    }
    o.color = i.color * cov;
    // 沿线参数 t 参与透视校正插值 → 还原出该像素对应的真实世界点，深度精确
    float4 cp = lerp(i.clipA, i.clipB, i.t);
    o.depth = saturate(cp.z / max(cp.w, 1e-6));
    return o;
}

// ============================================================================
// 4. 呈现前拷贝：把线性 MSAA 解析结果重新编码为 sRGB 写入交换链后备缓冲（UNORM）
// ============================================================================
float3 LinearToSrgb(float3 c)
{
    c = saturate(c);
    float3 lo = c * 12.92;
    float3 hi = 1.055 * pow(c, 1.0 / 2.4) - 0.055;
    return lerp(lo, hi, step(0.0031308, c));
}

struct BlitOut
{
    float4 pos : SV_Position;
    float2 uv : TEXCOORD0;
};

BlitOut BlitVS(uint vid : SV_VertexID)
{
    float2 q = float2((vid << 1) & 2, vid & 2);
    BlitOut o;
    o.pos = float4(q.x * 2.0 - 1.0, 1.0 - q.y * 2.0, 0.0, 1.0);
    o.uv = q; // 大三角形在可见区域的 uv 恰好铺满 0..1（x: -1→0, +1→1），着色器采样时由 Clamp 处理越界
    return o;
}

float4 BlitPS(BlitOut i) : SV_Target
{
    // sRGB 着色器资源视图读入时硬件已解码为线性；这里重新编码后写入 UNORM 后备缓冲
    float3 lin = gBlitTex.SampleLevel(gBlitSampler, i.uv, 0.0).rgb;
    return float4(LinearToSrgb(lin), 1.0);
}

// ============================================================================
// 5. 选中 / 拖动目标高亮：辉光（低分辨率掩膜 → 可分离高斯模糊 → 加色合成）
// ============================================================================
float4 GlowMaskPS(MeshVSOut i) : SV_Target
{
    // 只画选中的那些网格：不加光照，纯白当掩膜
    return float4(1.0, 1.0, 1.0, 1.0);
}

float4 GlowBlurPS(BlitOut i) : SV_Target
{
    // 5 抽可分离高斯（二项式权重 1:4:6:4:1 → 归一化），步长与方向由 gGlowParams.xy 给出
    float2 s = gGlowParams.xy;
    float3 c = gGlowTex.SampleLevel(gGlowSampler, i.uv, 0.0).rgb * 0.375;
    c += (gGlowTex.SampleLevel(gGlowSampler, i.uv + s, 0.0).rgb
        + gGlowTex.SampleLevel(gGlowSampler, i.uv - s, 0.0).rgb) * 0.25;
    c += (gGlowTex.SampleLevel(gGlowSampler, i.uv + s * 2.0, 0.0).rgb
        + gGlowTex.SampleLevel(gGlowSampler, i.uv - s * 2.0, 0.0).rgb) * 0.0625;
    return float4(c, 1.0);
}

float4 GlowCompositePS(BlitOut i) : SV_Target
{
    // gBlitTex（t1）在这里装的是清晰掩膜（物体本体），gGlowTex（t2）是模糊后的掩膜。
    // 相减 → 只在轮廓外侧留下光晕；本体只带一点自发光，原有材质细节照常可见。
    float3 sharp = gBlitTex.SampleLevel(gBlitSampler, i.uv, 0.0).rgb;
    float3 blur = gGlowTex.SampleLevel(gGlowSampler, i.uv, 0.0).rgb;
    float3 c = saturate(blur - sharp) + sharp * 0.07;
    // 加色混合（One/One）：只输出要叠到已解析画面上的线性辉光色
    return float4(c * gGlowColor.rgb * gGlowParams.z, 1.0);
}
""";

    private const ShaderFlags Flags = ShaderFlags.OptimizationLevel3;

    public static readonly Lazy<byte[]> BackdropVS = new(() => Compile("BackdropVS", "vs_5_0"));
    public static readonly Lazy<byte[]> BackdropPS = new(() => Compile("BackdropPS", "ps_5_0"));
    public static readonly Lazy<byte[]> MeshVS = new(() => Compile("MeshVS", "vs_5_0"));
    public static readonly Lazy<byte[]> MeshPS = new(() => Compile("MeshPS", "ps_5_0"));
    public static readonly Lazy<byte[]> LineVS = new(() => Compile("LineVS", "vs_5_0"));
    public static readonly Lazy<byte[]> LinePS = new(() => Compile("LinePS", "ps_5_0"));
    public static readonly Lazy<byte[]> BlitVS = new(() => Compile("BlitVS", "vs_5_0"));
    public static readonly Lazy<byte[]> BlitPS = new(() => Compile("BlitPS", "ps_5_0"));
    public static readonly Lazy<byte[]> GlowMaskPS = new(() => Compile("GlowMaskPS", "ps_5_0"));
    public static readonly Lazy<byte[]> GlowBlurPS = new(() => Compile("GlowBlurPS", "ps_5_0"));
    public static readonly Lazy<byte[]> GlowCompositePS = new(() => Compile("GlowCompositePS", "ps_5_0"));

    private static byte[] Compile(string entryPoint, string profile)
    {
        try
        {
            // D3DCompiler 对无 BOM 的 UTF-8 源码里出现的非 ASCII 字节（这里是中文注释）处理不稳定，
            // 会把后续代码错位；送编译前把非 ASCII 注释字符替换为空格（注释内容对编译结果无影响）。
            string ascii = AsciiOnly(Source);
            return Compiler.Compile(ascii, entryPoint, FileName, profile, Flags).ToArray();
        }
        catch (Exception ex)
        {
            throw new InvalidOperationException($"HLSL 编译失败：{entryPoint} ({profile})：{ex.Message}", ex);
        }
    }

    private static string AsciiOnly(string text)
    {
        const int Chunk = 4096;
        var sb = new System.Text.StringBuilder(text.Length);
        var buffer = new char[Chunk];
        for (int offset = 0; offset < text.Length; offset += Chunk)
        {
            int n = Math.Min(Chunk, text.Length - offset);
            text.CopyTo(offset, buffer, 0, n);
            for (int i = 0; i < n; i++)
                if (buffer[i] > 0x7F) buffer[i] = ' ';
            sb.Append(buffer, 0, n);
        }
        return sb.ToString();
    }
}
