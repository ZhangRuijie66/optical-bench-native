using System.Numerics;
using OpticalBench.Core.Render;

namespace OpticalBench.Render;

/// <summary>一条世界空间射线（<see cref="Direction"/> 为单位向量）。</summary>
public readonly record struct Ray(Vector3 Origin, Vector3 Direction);

/// <summary>
/// 相机数学：<see cref="CameraState"/> → 视图/投影矩阵、屏幕射线与投影。
/// <para>
/// 约定：世界坐标为右手系，1 单位 = 1 mm，XY 为台面、Z 朝上；相机以 Target 为中心做轨道环绕，
/// YawDeg 绕 Z 轴（0° 时相机位于 -Y 一侧），PitchDeg 为仰角。NDC 为 Direct3D 约定：
/// x 向右、y 向上（+1 在屏幕顶部）、深度 z ∈ [0, 1]（0 = 近裁剪面）。
/// </para>
/// 所有方法均为纯函数、线程安全。
/// </summary>
public static class CameraMath
{
    /// <summary>相机位置（世界坐标）。</summary>
    public static Vector3 EyePosition(CameraState cam)
    {
        ArgumentNullException.ThrowIfNull(cam);
        float yaw = cam.YawDeg * (MathF.PI / 180f);
        float pitch = Math.Clamp(cam.PitchDeg, -89.5f, 89.5f) * (MathF.PI / 180f);
        float cp = MathF.Cos(pitch);
        var offset = new Vector3(
            cp * MathF.Sin(yaw),
            -cp * MathF.Cos(yaw),
            MathF.Sin(pitch));
        float distance = MathF.Max(cam.Distance, 1e-3f);
        return cam.Target + offset * distance;
    }

    /// <summary>从相机指向目标的方向（单位向量）。</summary>
    public static Vector3 Forward(CameraState cam)
    {
        var eye = EyePosition(cam);
        var f = cam.Target - eye;
        float len = f.Length();
        return len > 1e-9f ? f / len : -Vector3.UnitZ;
    }

    /// <summary>视图矩阵（世界 → 视图，右手系，相机看向 -Z）。</summary>
    public static Matrix4x4 BuildView(CameraState cam)
    {
        var eye = EyePosition(cam);
        return Matrix4x4.CreateLookAt(eye, cam.Target, Vector3.UnitZ);
    }

    /// <summary>投影矩阵（视图 → 裁剪，右手系透视，深度映射到 D3D 的 [0, 1]）。</summary>
    public static Matrix4x4 BuildProjection(CameraState cam, float aspect)
    {
        ArgumentNullException.ThrowIfNull(cam);
        if (!(aspect > 0f) || float.IsInfinity(aspect)) aspect = 1f;
        float fov = Math.Clamp(cam.FovDeg, 1f, 170f) * (MathF.PI / 180f);
        float near = MathF.Max(cam.Near, 1e-4f);
        float far = MathF.Max(cam.Far, near + 1e-3f);
        return Matrix4x4.CreatePerspectiveFieldOfView(fov, aspect, near, far);
    }

    /// <summary>视图 × 投影（System.Numerics 行向量约定：v' = v * View * Projection）。</summary>
    public static Matrix4x4 BuildViewProjection(CameraState cam, float aspect)
        => BuildView(cam) * BuildProjection(cam, aspect);

    /// <summary>
    /// 由 NDC 坐标（x ∈ [-1,1] 向右，y ∈ [-1,1] 向上）构造世界空间射线。
    /// </summary>
    public static Ray ScreenRay(CameraState cam, float ndcX, float ndcY, float aspect)
    {
        var viewProj = BuildViewProjection(cam, aspect);
        if (!Matrix4x4.Invert(viewProj, out var inv))
            return new Ray(EyePosition(cam), Forward(cam));

        var nearH = Vector4.Transform(new Vector4(ndcX, ndcY, 0f, 1f), inv);
        var farH = Vector4.Transform(new Vector4(ndcX, ndcY, 1f, 1f), inv);
        var nearP = new Vector3(nearH.X, nearH.Y, nearH.Z) / nearH.W;
        var farP = new Vector3(farH.X, farH.Y, farH.Z) / farH.W;
        var dir = farP - nearP;
        float len = dir.Length();
        dir = len > 1e-12f ? dir / len : Forward(cam);
        return new Ray(nearP, dir);
    }

    /// <summary>
    /// 由屏幕像素坐标（左上角为原点，y 向下）构造世界空间射线。
    /// </summary>
    public static Ray ScreenRay(CameraState cam, float screenX, float screenY, float width, float height)
    {
        if (!(width > 0f)) width = 1f;
        if (!(height > 0f)) height = 1f;
        float ndcX = 2f * screenX / width - 1f;
        float ndcY = 1f - 2f * screenY / height;
        return ScreenRay(cam, ndcX, ndcY, width / height);
    }

    /// <summary>世界坐标 → NDC（x 右、y 上）。</summary>
    public static Vector2 WorldToNdc(CameraState cam, Vector3 world, float aspect)
    {
        var clip = Vector4.Transform(new Vector4(world, 1f), BuildViewProjection(cam, aspect));
        if (MathF.Abs(clip.W) < 1e-9f) clip.W = clip.W < 0f ? -1e-9f : 1e-9f;
        return new Vector2(clip.X / clip.W, clip.Y / clip.W);
    }

    /// <summary>世界坐标 → 屏幕像素坐标（左上角为原点，y 向下）。</summary>
    public static Vector2 WorldToScreen(CameraState cam, Vector3 world, float width, float height)
    {
        if (!(width > 0f)) width = 1f;
        if (!(height > 0f)) height = 1f;
        var ndc = WorldToNdc(cam, world, width / height);
        return new Vector2((ndc.X * 0.5f + 0.5f) * width, (0.5f - ndc.Y * 0.5f) * height);
    }

    /// <summary>世界坐标在裁剪空间中的深度（w 分量，便于判断是否在相机前方）。</summary>
    public static float ClipW(CameraState cam, Vector3 world, float aspect)
        => Vector4.Transform(new Vector4(world, 1f), BuildViewProjection(cam, aspect)).W;

    /// <summary>NDC（给定深度 z ∈ [0,1]）→ 世界坐标。</summary>
    public static Vector3 NdcToWorld(CameraState cam, float ndcX, float ndcY, float ndcDepth, float aspect)
    {
        var viewProj = BuildViewProjection(cam, aspect);
        if (!Matrix4x4.Invert(viewProj, out var inv))
            return cam.Target;
        var h = Vector4.Transform(new Vector4(ndcX, ndcY, ndcDepth, 1f), inv);
        return MathF.Abs(h.W) < 1e-12f ? cam.Target : new Vector3(h.X, h.Y, h.Z) / h.W;
    }

    /// <summary>屏幕像素坐标（含深度 z ∈ [0,1]）→ 世界坐标。</summary>
    public static Vector3 ScreenToWorld(CameraState cam, float screenX, float screenY, float ndcDepth, float width, float height)
    {
        if (!(width > 0f)) width = 1f;
        if (!(height > 0f)) height = 1f;
        float ndcX = 2f * screenX / width - 1f;
        float ndcY = 1f - 2f * screenY / height;
        return NdcToWorld(cam, ndcX, ndcY, ndcDepth, width / height);
    }

    /// <summary>
    /// 屏幕像素坐标 → 世界空间中水平面 z = planeZ 上的交点。射线与平面平行或不相交时返回 null。
    /// </summary>
    public static Vector3? ScreenToPlane(CameraState cam, float screenX, float screenY, float width, float height, float planeZ = 0f)
    {
        var ray = ScreenRay(cam, screenX, screenY, width, height);
        if (MathF.Abs(ray.Direction.Z) < 1e-8f) return null;
        float t = (planeZ - ray.Origin.Z) / ray.Direction.Z;
        return t >= 0f ? ray.Origin + ray.Direction * t : null;
    }
}
