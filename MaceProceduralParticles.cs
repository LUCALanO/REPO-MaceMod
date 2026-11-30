using UnityEngine;

namespace Mace;

/// <summary>
/// 重锤的程序化一次性粒子。
///
/// 【职责边界】
///   · 只做本地视觉：new GameObject + AddComponent&lt;ParticleSystem&gt;，完整配置后 Play 再 Emit，
///     按销毁延时 Destroy；不联网、不加 Rigidbody/Collider/HurtCollider、不修改材质资产；
///   · 材质由调用方传入（prefab 上序列化的 Particles/Standard Unlit 材质），
///     这里只赋给 ParticleSystemRenderer.sharedMaterial，null 时安全跳过；
///   · 不使用 Shader.Find，也不依赖任何粒子 prefab。
///
/// 【配置顺序】先设置 transform 与全部模块（main/emission/shape/renderer），
/// 再 Play，最后 Emit：避免 playOnAwake + Clear 的旧路径问题。
/// </summary>
internal static class MaceProceduralParticles
{
    // 尺寸非法（NaN/Infinity）时的回退值，与各效果原本的硬编码范围保持一致。
    private const float DefaultHitMinSize = 0.18f;
    private const float DefaultHitMaxSize = 0.30f;
    private const float DefaultShockwaveMinSize = 0.12f;
    private const float DefaultShockwaveMaxSize = 0.24f;
    private const float DefaultStunMinSize = 0.12f;
    private const float DefaultStunMaxSize = 0.20f;

    /// <summary>敌人命中火花：球状 burst，明显可见的中等粒径与向外速度。count 由调用方指定。</summary>
    internal static void SpawnHit(
        Vector3 position,
        Material material,
        int count,
        float destroyDelay,
        float minSize,
        float maxSize)
    {
        if (material == null || count <= 0)
            return;

        SanitizeSizeRange(ref minSize, ref maxSize, DefaultHitMinSize, DefaultHitMaxSize);

        ParticleSystem ps = Create("MaceHitParticles", position, Quaternion.identity, 1f, destroyDelay);

        var main = ps.main;
        main.duration = 0.2f;
        main.startLifetime = new ParticleSystem.MinMaxCurve(0.35f, 0.5f);
        main.startSpeed = new ParticleSystem.MinMaxCurve(3f, 5f);
        main.startSize = new ParticleSystem.MinMaxCurve(minSize, maxSize);
        main.startColor = Color.white;
        main.gravityModifier = 1.2f;
        // maxParticles 必须随本次数量调整，否则大数量会被上限截断。
        main.maxParticles = Mathf.Max(1, count);

        var shape = ps.shape;
        shape.shapeType = ParticleSystemShapeType.Sphere;
        shape.radius = 0.15f;
        shape.radiusThickness = 1f;

        ApplyRenderer(ps, material);
        PlayAndEmit(ps, count);
    }

    /// <summary>
    /// 冲击波：以特效中心为原点，在 [innerRadius, outerRadius] 环带与
    /// [minHeight, maxHeight] 高度范围内均匀随机爆发的密集体积；count 由调用方指定。
    /// </summary>
    internal static void SpawnShockwave(
        Vector3 position,
        Material material,
        float innerRadius,
        float outerRadius,
        float minHeight,
        float maxHeight,
        int count,
        float destroyDelay,
        float minSize,
        float maxSize)
    {
        if (material == null || count <= 0)
            return;

        SanitizeShockwaveRange(ref innerRadius, ref outerRadius, ref minHeight, ref maxHeight);
        SanitizeSizeRange(ref minSize, ref maxSize, DefaultShockwaveMinSize, DefaultShockwaveMaxSize);

        // 根节点不再缩放：范围完全由逐粒 EmitParams 的世界坐标决定。
        ParticleSystem ps = Create(
            "MaceShockwaveParticles",
            position,
            Quaternion.identity,
            1f,
            destroyDelay);

        var main = ps.main;
        main.duration = 0.3f;
        main.startLifetime = new ParticleSystem.MinMaxCurve(0.45f, 0.75f);
        main.startSpeed = new ParticleSystem.MinMaxCurve(5f, 9f);
        main.startSize = new ParticleSystem.MinMaxCurve(minSize, maxSize);
        main.startColor = Color.white;
        main.gravityModifier = 0.15f;
        // maxParticles 必须随本次数量调整，否则大数量会被上限截断。
        main.maxParticles = Mathf.Max(1, count);

        // 位置/速度全部由逐粒 EmitParams 指定，关闭 shape 避免双重定位。
        var shape = ps.shape;
        shape.enabled = false;

        ApplyRenderer(ps, material);
        ps.Play(false);

        // 面积均匀：在 [inner², outer²] 上均匀取值再开根，
        // 避免半径线性随机导致内圈过密、外圈稀疏。
        float innerRadiusSqr = innerRadius * innerRadius;
        float outerRadiusSqr = outerRadius * outerRadius;
        // 极大半径平方可能溢出为 Infinity：溢出时退化为半径线性随机，保证结果有限。
        bool useAreaUniform = IsFinite(innerRadiusSqr) && IsFinite(outerRadiusSqr);

        for (int i = 0; i < count; i++)
        {
            float angle = UnityEngine.Random.Range(0f, Mathf.PI * 2f);
            Vector3 direction = new Vector3(Mathf.Cos(angle), 0f, Mathf.Sin(angle));

            float radius = useAreaUniform
                ? Mathf.Sqrt(UnityEngine.Random.Range(innerRadiusSqr, outerRadiusSqr))
                : UnityEngine.Random.Range(innerRadius, outerRadius);
            float height = UnityEngine.Random.Range(minHeight, maxHeight);
            if (!IsFinite(radius))
                radius = 0f;
            if (!IsFinite(height))
                height = 0f;

            // 初速度以水平向外为主，叠加轻微向上分量，形成向外掀起的感觉。
            Vector3 velocity = direction * UnityEngine.Random.Range(5f, 9f)
                + Vector3.up * UnityEngine.Random.Range(0.2f, 1.2f);

            ParticleSystem.EmitParams emitParams = new ParticleSystem.EmitParams();
            emitParams.position = position + direction * radius + Vector3.up * height;
            emitParams.velocity = velocity;
            ps.Emit(emitParams, 1);
        }
    }

    /// <summary>范围眩晕：每个实际被眩晕的其他怪位置一个小 burst，静态短寿命；count 由调用方指定。</summary>
    internal static void SpawnStun(
        Vector3 position,
        Material material,
        int count,
        float destroyDelay,
        float minSize,
        float maxSize)
    {
        if (material == null || count <= 0)
            return;

        SanitizeSizeRange(ref minSize, ref maxSize, DefaultStunMinSize, DefaultStunMaxSize);

        ParticleSystem ps = Create("MaceStunParticles", position, Quaternion.identity, 1f, destroyDelay);

        var main = ps.main;
        main.duration = 0.2f;
        main.startLifetime = 0.3f;
        main.startSpeed = new ParticleSystem.MinMaxCurve(2f, 3f);
        main.startSize = new ParticleSystem.MinMaxCurve(minSize, maxSize);
        main.startColor = Color.white;
        main.gravityModifier = 0.6f;
        // maxParticles 必须随本次数量调整，否则大数量会被上限截断。
        main.maxParticles = Mathf.Max(1, count);

        var shape = ps.shape;
        shape.shapeType = ParticleSystemShapeType.Sphere;
        shape.radius = 0.2f;

        ApplyRenderer(ps, material);
        PlayAndEmit(ps, count);
    }

    /// <summary>负半径夹到 0、NaN/Infinity 归零；内外径/高度上下限颠倒时交换，保证区间合法。</summary>
    private static void SanitizeShockwaveRange(
        ref float innerRadius,
        ref float outerRadius,
        ref float minHeight,
        ref float maxHeight)
    {
        innerRadius = IsFinite(innerRadius) && innerRadius > 0f ? innerRadius : 0f;
        outerRadius = IsFinite(outerRadius) && outerRadius > 0f ? outerRadius : 0f;
        minHeight = IsFinite(minHeight) ? minHeight : 0f;
        maxHeight = IsFinite(maxHeight) ? maxHeight : 0f;

        if (innerRadius > outerRadius)
        {
            float swapRadius = innerRadius;
            innerRadius = outerRadius;
            outerRadius = swapRadius;
        }

        if (minHeight > maxHeight)
        {
            float swapHeight = minHeight;
            minHeight = maxHeight;
            maxHeight = swapHeight;
        }
    }

    /// <summary>
    /// 尺寸校验：NaN/Infinity 回退到该效果的默认值，负值夹到 0（保留用户设置语义），
    /// 上下限颠倒时交换，保证生成 MinMaxCurve 时区间合法。
    /// </summary>
    private static void SanitizeSizeRange(ref float minSize, ref float maxSize, float defaultMin, float defaultMax)
    {
        minSize = IsFinite(minSize) ? Mathf.Max(0f, minSize) : defaultMin;
        maxSize = IsFinite(maxSize) ? Mathf.Max(0f, maxSize) : defaultMax;

        if (minSize > maxSize)
        {
            float swapSize = minSize;
            minSize = maxSize;
            maxSize = swapSize;
        }
    }

    /// <summary>创建并完成通用模块配置；销毁延时在此登记一次。</summary>
    private static ParticleSystem Create(
        string name,
        Vector3 position,
        Quaternion rotation,
        float scale,
        float destroyDelay)
    {
        GameObject go = new GameObject(name);
        go.transform.SetPositionAndRotation(position, rotation);
        if (IsFinite(scale) && scale > 0f)
            go.transform.localScale = Vector3.one * scale;

        ParticleSystem ps = go.AddComponent<ParticleSystem>();

        var main = ps.main;
        main.duration = 0.2f;
        main.loop = false;
        main.playOnAwake = false;
        main.simulationSpace = ParticleSystemSimulationSpace.World;
        main.startLifetime = 0.4f;
        main.startSpeed = 1f;
        main.startSize = 0.2f;
        main.startColor = Color.white;
        main.gravityModifier = 0f;
        main.maxParticles = 32;

        // Emission 关闭：不按速率自动发射，全由调用方的 Emit(count) 控制。
        var emission = ps.emission;
        emission.enabled = false;

        float delay = IsFinite(destroyDelay) && destroyDelay >= 0.1f ? destroyDelay : 0.1f;
        UnityEngine.Object.Destroy(go, delay);

        return ps;
    }

    private static void ApplyRenderer(ParticleSystem ps, Material material)
    {
        ParticleSystemRenderer renderer = ps.GetComponent<ParticleSystemRenderer>();
        if (renderer == null)
            return;

        renderer.renderMode = ParticleSystemRenderMode.Billboard;
        renderer.sharedMaterial = material;
    }

    /// <summary>先 Play 再 Emit：即使 emission 关闭也不会自动喷发，只有本次 burst。</summary>
    private static void PlayAndEmit(ParticleSystem ps, int count)
    {
        if (count <= 0)
            return;

        ps.Play(false);
        ps.Emit(count);
    }

    private static bool IsFinite(float value)
    {
        return !float.IsNaN(value) && !float.IsInfinity(value);
    }
}
