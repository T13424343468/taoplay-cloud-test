using System;
using Android.Runtime;

namespace TaoPlay.Phone;

/// <summary>
/// AI 原生内核 JNI 包装（引擎接入班 2026-12-03，按 TaoAura.Video.Native/JNI_BRIDGE.md 签名）：
/// com.taolive.kernel.TaoAiJni（Java 源随包装包）↔ libtaoai.so（NDK 产物，随包或按需）。
/// 实现 AuraAiEnhancer.INativeAiKernel 接缝；任何异常向上抛由 AI 站关站兜底（帧直通引擎）。
/// 线程约束（JNI_BRIDGE.md）：单实例串行喂帧，与引擎渲染线程对齐。
/// </summary>
internal sealed class TaoAiKernelJni : TaoAura.Video.AuraAiEnhancer.INativeAiKernel
{
    private const string ClassDescriptor = "com/taolive/kernel/TaoAiJni";

    // 类引用进程级一次（单实例内核，类引用随进程生命周期，不随实例删——删错引用语义风险大于一个类引用）
    private static IntPtr _class;
    private static IntPtr _midInit, _midProcess, _midLevel, _midDispose;
    private static readonly object ClassInitLock = new();

    // DirectBuffer 包装缓存（零拷贝，AI 站插桩 12-03）：调用方（引擎管线）传稳定 HGlobal 指针，
    // 同指针同尺寸直接复用包装；指针/尺寸变化才重包。包装对象由 GC 托管本地引用，无需手删。
    private Java.Nio.ByteBuffer? _inWrap;
    private IntPtr _inWrapPtr;
    private int _inWrapBytes;
    private Java.Nio.ByteBuffer? _outWrap;
    private IntPtr _outWrapPtr;
    private int _outWrapBytes;
    private IntPtr _dimsArray; // 输出尺寸 Java int[]（每帧复用，免 JNI 数组分配）

    private static void EnsureClass()
    {
        lock (ClassInitLock)
        {
            if (_class != IntPtr.Zero) return;
            _class = JNIEnv.FindClass(ClassDescriptor);
            _midInit = JNIEnv.GetStaticMethodID(_class, "nativeInit", "(Ljava/lang/String;I)Z");
            _midProcess = JNIEnv.GetStaticMethodID(_class, "nativeProcessFrame",
                "(Ljava/nio/ByteBuffer;IILjava/nio/ByteBuffer;I[I)Z");
            _midLevel = JNIEnv.GetStaticMethodID(_class, "nativeApplyLevel", "(I)Z");
            _midDispose = JNIEnv.GetStaticMethodID(_class, "nativeDispose", "()V");
        }
    }

    /// <summary>装载模型资产（nativeInit，主线程一次；幂等）。失败返回 false=AI 站关。</summary>
    public bool Init(string assetDir)
    {
        EnsureClass();
        using var jstr = new Java.Lang.String(assetDir);
        return JNIEnv.CallStaticBooleanMethod(_class, _midInit, new JValue(jstr), new JValue(2));
    }

    /// <summary>超分一帧；返回 false=本帧放弃 AI（帧仍交引擎，不吞）。
    /// 零拷贝：DirectBuffer 直接包调用方内存（渲染线程单实例串行喂帧，包装按指针+尺寸缓存复用）。</summary>
    public bool ProcessFrame(IntPtr frameBuf, int frameBytes, int srcW, int srcH, IntPtr outBuf, int outBytes, out int outW, out int outH)
    {
        EnsureClass();
        outW = srcW;
        outH = srcH;
        var input = GetWrap(ref _inWrap, ref _inWrapPtr, ref _inWrapBytes, frameBuf, frameBytes);
        var output = GetWrap(ref _outWrap, ref _outWrapPtr, ref _outWrapBytes, outBuf, outBytes);
        if (_dimsArray == IntPtr.Zero)
            _dimsArray = JNIEnv.NewArray(new int[2]);
        try
        {
            bool ok = JNIEnv.CallStaticBooleanMethod(_class, _midProcess,
                new JValue(input), new JValue(srcW), new JValue(srcH),
                new JValue(output), new JValue(outBytes), new JValue(_dimsArray));
            if (!ok) return false;
            var dims = new int[2];
            JNIEnv.CopyArray(_dimsArray, dims);
            outW = dims[0];
            outH = dims[1];
            return true;
        }
        finally
        {
            // _dimsArray 跨帧复用，不删本地引用（单实例内核随进程生命周期）
        }
    }

    /// <summary>取 DirectBuffer 包装：同指针同尺寸复用，否则重包（调用方内存稳定期由调用方保证）。
    /// JNIEnv.NewDirectByteBuffer 返回本地引用 nint，转托管包装交 GC 托管生命周期。
    /// 包装失败直接抛——零拷贝是接缝前提，半拷贝会让输出帧到不了调用方；异常交 AI 站关站兜底（帧直通引擎）。</summary>
    private static Java.Nio.ByteBuffer GetWrap(ref Java.Nio.ByteBuffer? wrap, ref IntPtr ptr, ref int bytes, IntPtr buf, int len)
    {
        if (wrap is not null && ptr == buf && bytes == len) return wrap;
        nint h = JNIEnv.NewDirectByteBuffer(buf, len);
        if (h == 0)
            throw new InvalidOperationException("DirectBuffer 包装失败（JNIEnv.NewDirectByteBuffer 不可用）");
        var w = Java.Lang.Object.GetObject<Java.Nio.ByteBuffer>(h, JniHandleOwnership.TransferLocalRef)
            ?? throw new InvalidOperationException("DirectBuffer 包装转换失败");
        ptr = buf;
        bytes = len;
        wrap = w;
        return w;
    }

    /// <summary>切换运行口径（升降档时调用；切档失败返回 false=保持原口径）。</summary>
    public bool ApplyLevel(TaoAura.Video.AuraAiGovernor.RunLevel level)
    {
        EnsureClass();
        return JNIEnv.CallStaticBooleanMethod(_class, _midLevel, new JValue((int)level));
    }

    public void Dispose()
    {
        try
        {
            EnsureClass();
            JNIEnv.CallStaticVoidMethod(_class, _midDispose);
        }
        catch (Exception ex)
        {
            // 库已卸载等边界：释放自身即可，不向调用侧抛
            AppLog.W($"TaoAiKernelJni.Dispose: {ex.Message}");
        }
    }
}
