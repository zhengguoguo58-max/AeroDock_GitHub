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
/// GPU 硬件加速液态玻璃像素着色器（HLSL ps_3_0）：
/// - 胶囊 SDF 厚玻璃边缘凸透镜折射 + 内部有机液态流动波纹扭曲
/// - 物理 RGB 通道分离彩虹色散 + 边缘光谱棱镜微光
/// - 表面流动镜面高光 + 菲涅尔亮边 + 厚水晶水滴立体感
/// - 零均匀磨砂，中心清澈通透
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

    public static readonly DependencyProperty TimeProperty =
        DependencyProperty.Register(
            nameof(Time),
            typeof(double),
            typeof(LiquidGlassEffect),
            new UIPropertyMetadata(0.0, PixelShaderConstantCallback(0)));

    public static readonly DependencyProperty AspectProperty =
        DependencyProperty.Register(
            nameof(Aspect),
            typeof(double),
            typeof(LiquidGlassEffect),
            new UIPropertyMetadata(6.0, PixelShaderConstantCallback(1)));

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

    public Brush Input
    {
        get => (Brush)GetValue(InputProperty);
        set => SetValue(InputProperty, value);
    }

    public double Time
    {
        get => (double)GetValue(TimeProperty);
        set => SetValue(TimeProperty, value);
    }

    public double Aspect
    {
        get => (double)GetValue(AspectProperty);
        set => SetValue(AspectProperty, value);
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

    public LiquidGlassEffect()
    {
        if (CompiledShader != null)
        {
            PixelShader = CompiledShader;
            UpdateShaderValue(InputProperty);
            UpdateShaderValue(TimeProperty);
            UpdateShaderValue(AspectProperty);
            UpdateShaderValue(RefractionStrengthProperty);
            UpdateShaderValue(DispersionStrengthProperty);
            UpdateShaderValue(HighlightStrengthProperty);
        }
    }

    // ----------------------------------------------------------
    // HLSL ps_3_0 液态玻璃光学着色器源码
    // ----------------------------------------------------------
    private const string HlslSource = @"
sampler2D input : register(s0);

float Time               : register(c0);
float Aspect             : register(c1);
float RefractionStrength : register(c2);
float DispersionStrength : register(c3);
float HighlightStrength  : register(c4);

// Capsule SDF: negative inside, positive outside
float sdCapsule(float2 p, float halfSpan, float radius)
{
    p.x = abs(p.x) - halfSpan;
    p.x = max(p.x, 0.0);
    return length(p) - radius;
}

// Organic flowing liquid height field inside the capsule
float liquidWave(float2 p, float t)
{
    float w1 = sin(p.x * 2.15 + t * 0.55 + sin(p.y * 3.4 - t * 0.35) * 0.75);
    float w2 = cos(p.x * 3.60 - p.y * 2.80 - t * 0.42);
    float w3 = sin((p.x * 1.35 + p.y * 4.20) + t * 0.32);
    return (w1 * 0.48 + w2 * 0.30 + w3 * 0.22);
}

// Subtle optical prism rainbow spectrum
float3 spectrumColor(float phase)
{
    float3 c = 0.5 + 0.5 * cos(6.28318 * (phase + float3(0.00, 0.33, 0.67)));
    return saturate(c);
}

float4 main(float2 uv : TEXCOORD) : COLOR
{
    float asp = max(Aspect, 1.0);
    float radius = 0.495;
    float halfSpan = max(0.0, asp * 0.5 - radius);

    // Capsule coordinates: x in [-asp/2, asp/2], y in [-0.5, 0.5]
    float2 p = float2((uv.x - 0.5) * asp, uv.y - 0.5);

    float sdf = sdCapsule(p, halfSpan, radius);

    // Anti-aliased outer edge mask
    float aa = 0.014;
    float mask = 1.0 - smoothstep(-aa, aa * 0.35, sdf);
    if (mask <= 0.001)
    {
        return float4(0.0, 0.0, 0.0, 0.0);
    }

    // Distance inward from capsule boundary
    float d = max(0.0, -sdf);

    // Exact outward capsule normal
    float eps = 0.004;
    float gx = sdCapsule(p + float2(eps, 0.0), halfSpan, radius) - sdCapsule(p - float2(eps, 0.0), halfSpan, radius);
    float gy = sdCapsule(p + float2(0.0, eps), halfSpan, radius) - sdCapsule(p - float2(0.0, eps), halfSpan, radius);
    float2 edgeNormal = normalize(float2(gx, gy) + float2(1e-5, 0.0));

    // Thick water-drop bevel lens curvature along edge
    float rimWidth = 0.28;
    float rimT = 1.0 - saturate(d / rimWidth);
    float bevelSlope = pow(rimT, 2.05);

    // Internal flowing liquid ripple normal
    float wEps = 0.025;
    float wx = liquidWave(p + float2(wEps, 0.0), Time) - liquidWave(p - float2(wEps, 0.0), Time);
    float wy = liquidWave(p + float2(0.0, wEps), Time) - liquidWave(p - float2(0.0, wEps), Time);
    float2 waveNormal = float2(wx, wy) / (2.0 * wEps);

    // Couple wave distortion stronger near thick glass rim
    float waveWeight = 0.10 + 0.14 * rimT;
    float2 totalNormal = edgeNormal * (bevelSlope * 0.92) + waveNormal * waveWeight;

    // Background refraction UV offset
    float refractScale = 0.078 * RefractionStrength;
    float2 uvOffset = float2(totalNormal.x / asp, totalNormal.y) * refractScale;

    // Physical RGB chromatic aberration sampling
    float dispFactor = (0.18 + 0.30 * bevelSlope) * DispersionStrength;
    float2 uvR = clamp(uv - uvOffset * (1.0 + dispFactor), float2(0.003, 0.003), float2(0.997, 0.997));
    float2 uvG = clamp(uv - uvOffset,                      float2(0.003, 0.003), float2(0.997, 0.997));
    float2 uvB = clamp(uv - uvOffset * (1.0 - dispFactor), float2(0.003, 0.003), float2(0.997, 0.997));

    float3 refracted;
    refracted.r = tex2D(input, uvR).r;
    refracted.g = tex2D(input, uvG).g;
    refracted.b = tex2D(input, uvB).b;

    // 3D surface normal for Fresnel and flowing specular highlights
    float nx = clamp(totalNormal.x, -0.95, 0.95);
    float ny = clamp(totalNormal.y, -0.95, 0.95);
    float nz = sqrt(max(0.06, 1.0 - nx * nx - ny * ny));
    float3 N = normalize(float3(nx, ny, nz));
    float3 V = float3(0.0, 0.0, 1.0);

    // 1) Fresnel bright edge and glass thickness dark band
    float fresnel = pow(1.0 - saturate(N.z), 2.6);
    float outerRim = pow(1.0 - saturate(d / 0.11), 2.3);
    float innerThicknessDark = smoothstep(0.015, 0.055, d) * (1.0 - smoothstep(0.055, 0.16, d));

    // 2) Dual flowing specular highlights following the liquid ripples
    float3 L1 = normalize(float3(sin(Time * 0.38) * 0.45 - 0.25, -0.78, 0.58));
    float3 H1 = normalize(L1 + V);
    float spec1 = pow(saturate(dot(N, H1)), 38.0);
    float sheen1 = pow(saturate(dot(N, H1)), 10.0) * 0.22;

    float3 L2 = normalize(float3(cos(Time * 0.31) * 0.55 + 0.35, 0.72, 0.52));
    float3 H2 = normalize(L2 + V);
    float spec2 = pow(saturate(dot(N, H2)), 26.0) * 0.65;

    // 3) Subtle rainbow dispersion glow at curved edges
    float anglePhase = atan2(edgeNormal.y, edgeNormal.x) * 0.31831 + p.x * 0.16 + Time * 0.05;
    float3 prism = spectrumColor(anglePhase);
    float prismMask = saturate(outerRim * 0.85 + fresnel * 0.55) * (0.35 + 0.65 * abs(edgeNormal.x));
    float3 dispersionGlow = prism * prismMask * 0.34 * DispersionStrength;

    // 4) Combine refracted background + thickness + bright rim + flowing highlights + dispersion
    float3 color = refracted;

    color *= (1.0 - innerThicknessDark * 0.24);

    float topBottomRim = outerRim * (0.45 + 0.55 * abs(edgeNormal.y));
    float sideRim = outerRim * abs(edgeNormal.x);
    float3 rimLight = float3(1.0, 1.0, 1.0) * (topBottomRim * 0.62 + sideRim * 0.45 + fresnel * 0.26) * HighlightStrength;

    float3 flowingSpec = float3(1.0, 1.0, 1.0) * (spec1 * 0.88 + sheen1 + spec2 * 0.55) * HighlightStrength;

    float hairline = 1.0 - smoothstep(0.0, 0.028, d);
    float3 crispEdge = float3(1.0, 1.0, 1.0) * hairline * 0.48 * HighlightStrength;

    color = saturate(color + rimLight + flowingSpec + dispersionGlow + crispEdge);

    // Premultiplied alpha output
    return float4(color * mask, mask);
}
";

    // ----------------------------------------------------------
    // 运行时通过 Windows 系统 D3DCompiler_47.dll 编译 HLSL -> ps_3_0
    // ----------------------------------------------------------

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
