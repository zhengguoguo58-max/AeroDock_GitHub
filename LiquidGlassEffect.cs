using System;
using System.Diagnostics;
using System.IO;
using System.Runtime.InteropServices;
using System.Text;
using System.Windows;
using System.Windows.Media;
using System.Windows.Media.Effects;

namespace GlassDock;

/// <summary>
/// 高透高清物理光学液态玻璃 GPU 像素着色器（HLSL ps_3_0，对齐 GlassDesk PhysicalGlass 光学管线）：
/// - 中心高透高清（零白雾发灰、Blur=0 时 1:1 像素级锐利通透）
/// - 连续曲率圆角 / 胶囊 SDF（同时适配 Dock 胶囊与大展板连续圆角）
/// - 曲面玻璃倒角高度场 + 3D 斯涅尔定律折射（IOR = 1.50）
/// - 边缘 R/G/B 独立折射率物理棱镜色散（中心零彩边）
/// - 物理像素级可控模糊半径（Dock 与大展板模糊度滑块手感一致）
/// - GGX + Smith + 电介质菲涅尔 PBR 镜面高光 + 每帧精确 UV 重投影（拖动零抽帧）
/// </summary>
public sealed class LiquidGlassEffect : ShaderEffect
{
    private static readonly PixelShader? CompiledShader = CompileLiquidGlassShader();

    public static bool IsSupported => CompiledShader != null;

    public static readonly DependencyProperty InputProperty =
        RegisterPixelShaderSamplerProperty(
            nameof(Input),
            typeof(LiquidGlassEffect),
            0);

    public static readonly DependencyProperty AspectProperty =
        DependencyProperty.Register(
            nameof(Aspect),
            typeof(double),
            typeof(LiquidGlassEffect),
            new UIPropertyMetadata(6.0, PixelShaderConstantCallback(0)));

    public static readonly DependencyProperty CornerRadiusNormProperty =
        DependencyProperty.Register(
            nameof(CornerRadiusNorm),
            typeof(double),
            typeof(LiquidGlassEffect),
            new UIPropertyMetadata(0.495, PixelShaderConstantCallback(1)));

    public static readonly DependencyProperty RefractionStrengthProperty =
        DependencyProperty.Register(
            nameof(RefractionStrength),
            typeof(double),
            typeof(LiquidGlassEffect),
            new UIPropertyMetadata(1.0, PixelShaderConstantCallback(2)));

    public static readonly DependencyProperty DispersionStrengthProperty =
        DependencyProperty.Register(
            nameof(DispersionStrength),
            typeof(double),
            typeof(LiquidGlassEffect),
            new UIPropertyMetadata(1.0, PixelShaderConstantCallback(3)));

    public static readonly DependencyProperty HighlightStrengthProperty =
        DependencyProperty.Register(
            nameof(HighlightStrength),
            typeof(double),
            typeof(LiquidGlassEffect),
            new UIPropertyMetadata(1.0, PixelShaderConstantCallback(4)));

    /// <summary>
    /// 纹理空间垂直方向模糊半径（= 目标物理模糊像素 / 捕获纹理高度）。
    /// 为 0 时完全单点高清采样，零模糊。
    /// </summary>
    public static readonly DependencyProperty BlurRadiusUvYProperty =
        DependencyProperty.Register(
            nameof(BlurRadiusUvY),
            typeof(double),
            typeof(LiquidGlassEffect),
            new UIPropertyMetadata(0.0, PixelShaderConstantCallback(5)));

    public static readonly DependencyProperty TintOpacityProperty =
        DependencyProperty.Register(
            nameof(TintOpacity),
            typeof(double),
            typeof(LiquidGlassEffect),
            new UIPropertyMetadata(0.04, PixelShaderConstantCallback(6)));

    /// <summary>
    /// 面板左上角在捕获背景纹理中的归一化 UV 坐标（用于每帧无延迟重投影）。
    /// </summary>
    public static readonly DependencyProperty PanelUvMinProperty =
        DependencyProperty.Register(
            nameof(PanelUvMin),
            typeof(Point),
            typeof(LiquidGlassEffect),
            new UIPropertyMetadata(new Point(0.0, 0.0), PixelShaderConstantCallback(7)));

    /// <summary>
    /// 面板右下角在捕获背景纹理中的归一化 UV 坐标（用于每帧无延迟重投影）。
    /// </summary>
    public static readonly DependencyProperty PanelUvMaxProperty =
        DependencyProperty.Register(
            nameof(PanelUvMax),
            typeof(Point),
            typeof(LiquidGlassEffect),
            new UIPropertyMetadata(new Point(1.0, 1.0), PixelShaderConstantCallback(8)));

    public Brush Input
    {
        get => (Brush)GetValue(InputProperty);
        set => SetValue(InputProperty, value);
    }

    public double Aspect
    {
        get => (double)GetValue(AspectProperty);
        set => SetValue(AspectProperty, value);
    }

    public double CornerRadiusNorm
    {
        get => (double)GetValue(CornerRadiusNormProperty);
        set => SetValue(CornerRadiusNormProperty, value);
    }

    public double RefractionStrength
    {
        get => (double)GetValue(RefractionStrengthProperty);
        set => SetValue(RefractionStrengthProperty, value);
    }

    public double DispersionStrength
    {
        get => (double)GetValue(DispersionStrengthProperty);
        set => SetValue(DispersionStrengthProperty, value);
    }

    public double HighlightStrength
    {
        get => (double)GetValue(HighlightStrengthProperty);
        set => SetValue(HighlightStrengthProperty, value);
    }

    public double BlurRadiusUvY
    {
        get => (double)GetValue(BlurRadiusUvYProperty);
        set => SetValue(BlurRadiusUvYProperty, value);
    }

    public double TintOpacity
    {
        get => (double)GetValue(TintOpacityProperty);
        set => SetValue(TintOpacityProperty, value);
    }

    public Point PanelUvMin
    {
        get => (Point)GetValue(PanelUvMinProperty);
        set => SetValue(PanelUvMinProperty, value);
    }

    public Point PanelUvMax
    {
        get => (Point)GetValue(PanelUvMaxProperty);
        set => SetValue(PanelUvMaxProperty, value);
    }

    public LiquidGlassEffect()
    {
        if (CompiledShader != null)
        {
            PixelShader = CompiledShader;
            UpdateShaderValue(InputProperty);
            UpdateShaderValue(AspectProperty);
            UpdateShaderValue(CornerRadiusNormProperty);
            UpdateShaderValue(RefractionStrengthProperty);
            UpdateShaderValue(DispersionStrengthProperty);
            UpdateShaderValue(HighlightStrengthProperty);
            UpdateShaderValue(BlurRadiusUvYProperty);
            UpdateShaderValue(TintOpacityProperty);
            UpdateShaderValue(PanelUvMinProperty);
            UpdateShaderValue(PanelUvMaxProperty);
        }
    }

    // ----------------------------------------------------------
    // HLSL ps_3_0 High-Clarity Physical Liquid Glass Shader
    // (Pure ASCII inside HlslSource to guarantee exact byte length)
    // ----------------------------------------------------------
    private const string HlslSource = @"
sampler2D input : register(s0);

float  Aspect             : register(c0);
float  CornerRadiusNorm   : register(c1);
float  RefractionStrength : register(c2);
float  DispersionStrength : register(c3);
float  HighlightStrength  : register(c4);
float  BlurRadiusUvY      : register(c5);
float  TintOpacity        : register(c6);
float2 PanelUvMin         : register(c7);
float2 PanelUvMax         : register(c8);

// Continuous curvature rounded-rect / capsule SDF (negative inside, positive outside)
float sdContinuousBox(float2 p, float2 halfSize, float radius)
{
    float r = clamp(radius, 0.02, min(halfSize.x, halfSize.y));
    float2 q = abs(p) - (halfSize - float2(r, r));
    float2 outside = max(q, 0.0);

    float capsuleBlend = smoothstep(0.36, 0.48, r);
    float n = lerp(2.55, 2.0, capsuleBlend);
    float cornerLen = pow(pow(outside.x + 1e-6, n) + pow(outside.y + 1e-6, n), 1.0 / n);

    return cornerLen + min(max(q.x, q.y), 0.0) - r;
}

// Map panel [0,1] UV into captured backdrop UV using per-frame reprojection bounds
float2 panelToTexUv(float2 panelUv)
{
    float2 texUv = lerp(PanelUvMin, PanelUvMax, panelUv);
    return clamp(texUv, float2(0.001, 0.001), float2(0.999, 0.999));
}

// 3D Snell law refraction offset in normalized panel height space
float2 snellOffset(float3 N, float ior, float thickness)
{
    float3 I = float3(0.0, 0.0, -1.0);
    float eta = 1.0 / max(ior, 1.01);
    float cosi = clamp(-dot(I, N), 0.0, 1.0);
    float k = 1.0 - eta * eta * (1.0 - cosi * cosi);
    if (k <= 0.0001)
    {
        return N.xy * thickness * 0.65;
    }
    float3 T = eta * I + (eta * cosi - sqrt(k)) * N;
    return (T.xy / max(0.25, abs(T.z))) * thickness;
}

// GGX (Trowbridge-Reitz) normal distribution function
float distributionGGX(float NdotH, float alpha)
{
    float a2 = alpha * alpha;
    float denom = NdotH * NdotH * (a2 - 1.0) + 1.0;
    return a2 / max(0.0001, 3.14159265 * denom * denom);
}

// Smith height-correlated visibility term
float visibilitySmith(float NdotV, float NdotL, float alpha)
{
    float a2 = alpha * alpha;
    float ggxV = NdotL * sqrt(NdotV * NdotV * (1.0 - a2) + a2);
    float ggxL = NdotV * sqrt(NdotL * NdotL * (1.0 - a2) + a2);
    return 0.5 / max(0.0001, ggxV + ggxL);
}

float3 toLinear(float3 c)
{
    return pow(max(c, 0.0), 2.2);
}

float3 toSrgb(float3 c)
{
    return pow(max(c, 0.0), 1.0 / 2.2);
}

// Crisp single-tap when blur == 0; lush 2-ring 17-tap Gaussian disk blur when user raises blur slider
float3 sampleBackdrop(float2 texUv, float radiusUvY, float texAspect)
{
    if (radiusUvY <= 0.00025)
    {
        return tex2D(input, texUv).rgb;
    }

    float2 rOut = float2(radiusUvY / max(texAspect, 0.5), radiusUvY);
    float2 rIn  = rOut * 0.48;

    float3 sum = tex2D(input, texUv).rgb * 0.16;

    // Inner ring (8 taps, cardinal + diagonal)
    sum += tex2D(input, clamp(texUv + float2( rIn.x,    0.0), 0.001, 0.999)).rgb * 0.065;
    sum += tex2D(input, clamp(texUv + float2(-rIn.x,    0.0), 0.001, 0.999)).rgb * 0.065;
    sum += tex2D(input, clamp(texUv + float2(   0.0,  rIn.y), 0.001, 0.999)).rgb * 0.065;
    sum += tex2D(input, clamp(texUv + float2(   0.0, -rIn.y), 0.001, 0.999)).rgb * 0.065;

    float2 dIn = rIn * 0.7071;
    sum += tex2D(input, clamp(texUv + float2( dIn.x,  dIn.y), 0.001, 0.999)).rgb * 0.055;
    sum += tex2D(input, clamp(texUv + float2(-dIn.x,  dIn.y), 0.001, 0.999)).rgb * 0.055;
    sum += tex2D(input, clamp(texUv + float2( dIn.x, -dIn.y), 0.001, 0.999)).rgb * 0.055;
    sum += tex2D(input, clamp(texUv + float2(-dIn.x, -dIn.y), 0.001, 0.999)).rgb * 0.055;

    // Outer ring rotated by 22.5 deg (cos=0.9239, sin=0.3827) for smooth ghost-free heavy blur
    float2 a1 = float2(rOut.x * 0.9239, rOut.y * 0.3827);
    float2 a2 = float2(rOut.x * 0.3827, rOut.y * 0.9239);
    sum += tex2D(input, clamp(texUv + float2( a1.x,  a1.y), 0.001, 0.999)).rgb * 0.045;
    sum += tex2D(input, clamp(texUv + float2(-a1.x,  a1.y), 0.001, 0.999)).rgb * 0.045;
    sum += tex2D(input, clamp(texUv + float2( a1.x, -a1.y), 0.001, 0.999)).rgb * 0.045;
    sum += tex2D(input, clamp(texUv + float2(-a1.x, -a1.y), 0.001, 0.999)).rgb * 0.045;
    sum += tex2D(input, clamp(texUv + float2( a2.x,  a2.y), 0.001, 0.999)).rgb * 0.045;
    sum += tex2D(input, clamp(texUv + float2(-a2.x,  a2.y), 0.001, 0.999)).rgb * 0.045;
    sum += tex2D(input, clamp(texUv + float2( a2.x, -a2.y), 0.001, 0.999)).rgb * 0.045;
    sum += tex2D(input, clamp(texUv + float2(-a2.x, -a2.y), 0.001, 0.999)).rgb * 0.045;

    return sum;
}

float4 main(float2 uv : TEXCOORD) : COLOR
{
    float asp = max(Aspect, 1.0);
    float2 halfSize = float2(asp * 0.5, 0.5);
    float2 p = float2((uv.x - 0.5) * asp, uv.y - 0.5);

    float r = clamp(CornerRadiusNorm, 0.025, 0.495);
    float sdf = sdContinuousBox(p, halfSize, r);

    // Anti-aliased outer edge mask
    float aa = 0.008;
    float mask = 1.0 - smoothstep(-aa, aa * 0.35, sdf);
    if (mask <= 0.001)
    {
        return float4(0.0, 0.0, 0.0, 0.0);
    }

    float d = max(0.0, -sdf);

    // Outward SDF normal
    float eps = 0.003;
    float gx = sdContinuousBox(p + float2(eps, 0.0), halfSize, r) - sdContinuousBox(p - float2(eps, 0.0), halfSize, r);
    float gy = sdContinuousBox(p + float2(0.0, eps), halfSize, r) - sdContinuousBox(p - float2(0.0, eps), halfSize, r);
    float2 edgeNormal = normalize(float2(gx, gy) + float2(1e-5, 0.0));

    // Curved glass meniscus bevel along perimeter, crystal-flat optical center
    float bevelWidth = clamp(r * 0.46, 0.042, 0.22);
    float u = saturate(d / bevelWidth);
    float oneMinusU = 1.0 - u;

    float domeDenom = sqrt(max(0.05, 1.0 - oneMinusU * oneMinusU * 0.93));
    float slope = (oneMinusU / domeDenom) * (1.0 - smoothstep(0.70, 1.0, u));
    float bevelWeight = pow(oneMinusU, 1.75);

    float normalTilt = clamp(slope * 0.78 * RefractionStrength, 0.0, 1.45);
    float3 N = normalize(float3(edgeNormal * normalTilt, 1.0));
    float3 V = float3(0.0, 0.0, 1.0);
    float NdotV = saturate(N.z);

    // Physical Snell refraction + subtle center optical magnification
    float baseIor = 1.50;
    float glassThickness = 0.115 * RefractionStrength;
    float2 faceMag = -p * (0.0025 * RefractionStrength * (1.0 - bevelWeight));

    // Per-channel RGB chromatic dispersion on curved bevel rim only
    float rimDispMask = saturate(pow(oneMinusU, 1.95) * 1.2);
    float dispDelta = 0.085 * DispersionStrength * rimDispMask;

    float2 offR = snellOffset(N, baseIor - dispDelta, glassThickness) + faceMag;
    float2 offG = snellOffset(N, baseIor,             glassThickness) + faceMag;
    float2 offB = snellOffset(N, baseIor + dispDelta, glassThickness) + faceMag;

    float2 uvR = panelToTexUv(uv + float2(offR.x / asp, offR.y));
    float2 uvG = panelToTexUv(uv + float2(offG.x / asp, offG.y));
    float2 uvB = panelToTexUv(uv + float2(offB.x / asp, offB.y));

    // Compute captured texture aspect for isotropic circular blur
    float2 spanUv = max(float2(0.05, 0.05), PanelUvMax - PanelUvMin);
    float texAspect = asp * (spanUv.y / spanUv.x);

    // Center follows user blur slider (0 = razor-sharp HD), bevel rim stays even crisper
    float lodBlur = BlurRadiusUvY * lerp(1.0, 0.18, bevelWeight);

    float3 refracted;
    if (dispDelta > 0.0015)
    {
        float3 baseCol = sampleBackdrop(uvG, lodBlur, texAspect);
        float rCol = sampleBackdrop(uvR, lodBlur * 0.35, texAspect).r;
        float bCol = sampleBackdrop(uvB, lodBlur * 0.35, texAspect).b;
        refracted = float3(rCol, baseCol.g, bCol);
    }
    else
    {
        refracted = sampleBackdrop(uvG, lodBlur, texAspect);
    }

    // Preserve full HD contrast & vibrancy; apply ultra-subtle glass absorption & crystal tint
    float3 linColor = toLinear(refracted);

    // Subtle glass thickness dark refraction band right inside the outer highlight
    float thicknessBand = smoothstep(0.006, 0.032, d) * (1.0 - smoothstep(0.032, 0.115, d));
    linColor *= (1.0 - thicknessBand * 0.12);

    // Perceptual sRGB glass body tint so Opacity slider has clear, dramatic range (0% clear -> 100% rich glass)
    float3 srgbBase = toSrgb(linColor);
    float tintAmt = saturate(TintOpacity);
    float3 glassBodyColor = float3(0.11, 0.13, 0.18);
    float3 crystalSheen = float3(0.92, 0.96, 1.00);
    // Blend sleek dark-glass depth + subtle cool surface reflection
    float3 tintedSrgb = lerp(srgbBase, glassBodyColor, tintAmt * 0.78 * (0.72 + 0.28 * (1.0 - bevelWeight)));
    tintedSrgb = lerp(tintedSrgb, crystalSheen, tintAmt * 0.14 * (1.0 - bevelWeight));
    linColor = toLinear(tintedSrgb);

    // PBR Microfacet BRDF (GGX + Smith + Dielectric F0 = 0.04)
    float F0 = 0.04;
    float fresnel = F0 + (1.0 - F0) * pow(1.0 - NdotV, 5.0);
    float roughness = lerp(0.42, 0.28, bevelWeight);
    float alpha = roughness * roughness;

    float3 L1 = normalize(float3(-0.20, -0.80, 0.56));
    float3 H1 = normalize(L1 + V);
    float NdotL1 = saturate(dot(N, L1));
    float NdotH1 = saturate(dot(N, H1));
    float spec1 = distributionGGX(NdotH1, alpha) * visibilitySmith(NdotV, max(NdotL1, 0.05), alpha) * fresnel * NdotL1;

    float3 L2 = normalize(float3(0.26, 0.82, 0.51));
    float3 H2 = normalize(L2 + V);
    float NdotL2 = saturate(dot(N, L2));
    float NdotH2 = saturate(dot(N, H2));
    float spec2 = distributionGGX(NdotH2, alpha * 1.25) * visibilitySmith(NdotV, max(NdotL2, 0.05), alpha * 1.25) * fresnel * NdotL2;

    float outerRim = pow(1.0 - saturate(d / (bevelWidth * 0.48)), 2.6);
    float topRimBias = 0.38 + 0.62 * saturate(-edgeNormal.y * 0.88 + 0.32);
    float hairline = 1.0 - smoothstep(0.0, 0.014, d);

    float3 envRim = float3(0.95, 0.98, 1.0) * (fresnel * 0.32 + outerRim * topRimBias * 0.16);
    float3 pbrSpec = float3(1.0, 1.0, 1.0) * (spec1 * 1.35 + spec2 * 0.58);
    float3 crispEdge = float3(0.97, 0.99, 1.0) * hairline * (0.20 + 0.22 * topRimBias);

    linColor += (envRim + pbrSpec + crispEdge) * HighlightStrength;

    float3 finalColor = saturate(toSrgb(linColor));
    return float4(finalColor * mask, mask);
}
";

    [DllImport("D3DCompiler_47.dll", EntryPoint = "D3DCompile", CallingConvention = CallingConvention.StdCall)]
    private static extern int D3DCompileSys(
        [MarshalAs(UnmanagedType.LPStr)] string pSrcData,
        UIntPtr srcDataSize,
        [MarshalAs(UnmanagedType.LPStr)] string? pSourceName,
        IntPtr pDefines,
        IntPtr pInclude,
        [MarshalAs(UnmanagedType.LPStr)] string pEntrypoint,
        [MarshalAs(UnmanagedType.LPStr)] string pTarget,
        uint flags1,
        uint flags2,
        out IntPtr ppCode,
        out IntPtr ppErrorMsgs);

    [DllImport("D3DCompiler_47_cor3.dll", EntryPoint = "D3DCompile", CallingConvention = CallingConvention.StdCall)]
    private static extern int D3DCompileCor3(
        [MarshalAs(UnmanagedType.LPStr)] string pSrcData,
        UIntPtr srcDataSize,
        [MarshalAs(UnmanagedType.LPStr)] string? pSourceName,
        IntPtr pDefines,
        IntPtr pInclude,
        [MarshalAs(UnmanagedType.LPStr)] string pEntrypoint,
        [MarshalAs(UnmanagedType.LPStr)] string pTarget,
        uint flags1,
        uint flags2,
        out IntPtr ppCode,
        out IntPtr ppErrorMsgs);

    [UnmanagedFunctionPointer(CallingConvention.StdCall)]
    private delegate IntPtr GetBufferPointerDelegate(IntPtr self);

    [UnmanagedFunctionPointer(CallingConvention.StdCall)]
    private delegate UIntPtr GetBufferSizeDelegate(IntPtr self);

    private static PixelShader? CompileLiquidGlassShader()
    {
        IntPtr codeBlob = IntPtr.Zero;
        IntPtr errorBlob = IntPtr.Zero;

        try
        {
            byte[] srcBytes = Encoding.ASCII.GetBytes(HlslSource);
            int hr;

            try
            {
                hr = D3DCompileSys(
                    HlslSource,
                    (UIntPtr)srcBytes.Length,
                    "LiquidGlass.hlsl",
                    IntPtr.Zero,
                    IntPtr.Zero,
                    "main",
                    "ps_3_0",
                    0,
                    0,
                    out codeBlob,
                    out errorBlob);
            }
            catch (DllNotFoundException)
            {
                hr = D3DCompileCor3(
                    HlslSource,
                    (UIntPtr)srcBytes.Length,
                    "LiquidGlass.hlsl",
                    IntPtr.Zero,
                    IntPtr.Zero,
                    "main",
                    "ps_3_0",
                    0,
                    0,
                    out codeBlob,
                    out errorBlob);
            }

            if (hr != 0 || codeBlob == IntPtr.Zero)
            {
                string errText = ReadBlobAsString(errorBlob);
                Debug.WriteLine("LiquidGlass HLSL 编译失败 hr=0x" + hr.ToString("X8") + " " + errText);
                return null;
            }

            byte[] bytecode = ReadBlobBytes(codeBlob);
            if (bytecode.Length == 0)
                return null;

            PixelShader shader = new PixelShader
            {
                ShaderRenderMode = ShaderRenderMode.Auto
            };

            using MemoryStream ms = new MemoryStream(bytecode);
            shader.SetStreamSource(ms);
            shader.Freeze();
            return shader;
        }
        catch (Exception ex)
        {
            Debug.WriteLine("LiquidGlass Shader 初始化失败: " + ex.Message);
            return null;
        }
        finally
        {
            if (codeBlob != IntPtr.Zero)
                Marshal.Release(codeBlob);

            if (errorBlob != IntPtr.Zero)
                Marshal.Release(errorBlob);
        }
    }

    private static byte[] ReadBlobBytes(IntPtr blob)
    {
        if (blob == IntPtr.Zero)
            return Array.Empty<byte>();

        IntPtr vtable = Marshal.ReadIntPtr(blob);
        IntPtr getPtrAddr = Marshal.ReadIntPtr(vtable, IntPtr.Size * 3);
        IntPtr getSizeAddr = Marshal.ReadIntPtr(vtable, IntPtr.Size * 4);

        GetBufferPointerDelegate getPtr =
            Marshal.GetDelegateForFunctionPointer<GetBufferPointerDelegate>(getPtrAddr);
        GetBufferSizeDelegate getSize =
            Marshal.GetDelegateForFunctionPointer<GetBufferSizeDelegate>(getSizeAddr);

        IntPtr dataPtr = getPtr(blob);
        int size = (int)getSize(blob);

        if (dataPtr == IntPtr.Zero || size <= 0)
            return Array.Empty<byte>();

        byte[] bytes = new byte[size];
        Marshal.Copy(dataPtr, bytes, 0, size);
        return bytes;
    }

    private static string ReadBlobAsString(IntPtr blob)
    {
        byte[] bytes = ReadBlobBytes(blob);
        if (bytes.Length == 0)
            return "";
        return Encoding.ASCII.GetString(bytes).TrimEnd('\0');
    }
}
