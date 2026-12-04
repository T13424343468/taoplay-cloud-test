package com.taolive.kernel;

/**
 * TaoAI 原生内核 JNI 声明（引擎接入班 2026-12-03，按 TaoAura.Video.Native/JNI_BRIDGE.md 签名）。
 * 实现在 libtaoai.so（NDK 产物，随包或按需）；库未装载时调用 native 方法抛 UnsatisfiedLinkError，
 * C# 侧装载流程先显式 LoadLibrary 并全程 try/catch——AI 站关，帧直通引擎，播放不受影响。
 */
public final class TaoAiJni {
    private TaoAiJni() {}

    public static native boolean nativeInit(String assetDir, int numThreads);

    public static native boolean nativeProcessFrame(java.nio.ByteBuffer input, int srcW, int srcH,
                                                    java.nio.ByteBuffer output, int outBytes, int[] outDims);

    public static native boolean nativeApplyLevel(int level);

    public static native void nativeDispose();
}
