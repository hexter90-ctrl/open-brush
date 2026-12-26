// ML person segmentation for TouchFX (replaces motion differencing as
// the primary person detector: a still person stays segmented, and
// several people in frame all land in the same person mask).
// Model: DeepLab v3 MobileNet, 257x257, 21 PASCAL VOC classes
// (person = 15), Apache-2.0 (see Assets/Resources/TouchFx/NOTICE.txt).
// The previous MediaPipe selfie model used the MediaPipe custom op
// Convolution2DTransposeBias, which plain TFLite cannot run
// (headset: "unresolved custom op", node 244) -- DeepLab uses only
// standard TFLite operators, verified by local inference before
// shipping. Overlapping people merge into one mask region -- this is
// semantic segmentation, not per-instance tracking.
// Runtime: TensorFlow Lite 2.16.1 Java API (Apache-2.0) bundled as
// AARs in Assets/Plugins/Android. Input/output go through direct
// ByteBuffers whose native addresses are written/read with
// Marshal.Copy, the same pattern as the PCA frame reader (passing a
// managed array to Java would copy it and never bring data back).
// Init() must run on the main thread; Run() runs on a worker thread.
using System;
using System.Diagnostics;
using System.Runtime.InteropServices;
using UnityEngine;

namespace TiltBrush
{
    public class PersonSegmenter
    {
        public const int InputSize = 257;
        private const int Classes = 21;
        private const int PersonClass = 15;
        public bool Ready { get; private set; }
        public string Status { get; private set; } = "ML: 미초기화";
        public float LastInferenceMs { get; private set; }
        public float MaskCoverage { get; private set; }
        public float MaskMax { get; private set; }
        public int InferenceCount { get; private set; }
        public long LastMaskTicks { get; private set; }
        public bool MaskFresh =>
            LastMaskTicks != 0 &&
            DateTime.UtcNow.Ticks - LastMaskTicks < TimeSpan.TicksPerSecond;

        private readonly float[] m_Input = new float[InputSize * InputSize * 3];
        private readonly float[] m_Output = new float[InputSize * InputSize * Classes];
        private readonly float[] m_Mask = new float[InputSize * InputSize];
        private readonly object m_MaskLock = new object();
        [ThreadStatic] private static bool s_ThreadAttached;

#if UNITY_ANDROID && !UNITY_EDITOR
        private AndroidJavaObject m_Interpreter;
        private AndroidJavaObject m_ModelBuffer;
        private AndroidJavaObject m_InputBuffer;
        private AndroidJavaObject m_OutputBuffer;
        private IntPtr m_InputAddr;
        private IntPtr m_OutputAddr;
#endif

        // Main thread. Loads the bundled model and creates the TFLite
        // interpreter. Returns false (with Status set) on any failure
        // so the caller can fall back to motion differencing.
        public bool Init()
        {
            if (Ready) return true;
#if UNITY_ANDROID && !UNITY_EDITOR
            try
            {
                var asset = Resources.Load<TextAsset>("TouchFx/deeplab_person");
                if (asset == null || asset.bytes == null || asset.bytes.Length == 0)
                {
                    Status = "ML: 모델 파일 없음 (Resources/TouchFx)";
                    return false;
                }
                byte[] model = asset.bytes;
                m_ModelBuffer = AllocateDirect(model.Length);
                // Java reads the copy Unity marshals in; that direction
                // is safe (unlike Java writing into a managed array).
                m_ModelBuffer.Call<AndroidJavaObject>("put", model);
                m_ModelBuffer.Call<AndroidJavaObject>("rewind");

                var options = new AndroidJavaObject(
                    "org.tensorflow.lite.Interpreter$Options");
                options.Call<AndroidJavaObject>("setNumThreads", 4);
                try { options.Call<AndroidJavaObject>("setUseXNNPACK", true); }
                catch { /* older runtime: plain CPU still works */ }
                m_Interpreter = new AndroidJavaObject(
                    "org.tensorflow.lite.Interpreter", m_ModelBuffer, options);
                options.Dispose();

                m_InputBuffer = AllocateDirect(InputSize * InputSize * 3 * 4);
                m_OutputBuffer = AllocateDirect(InputSize * InputSize * Classes * 4);
                unsafe
                {
                    m_InputAddr = (IntPtr)AndroidJNI.GetDirectBufferAddress(
                        m_InputBuffer.GetRawObject());
                    m_OutputAddr = (IntPtr)AndroidJNI.GetDirectBufferAddress(
                        m_OutputBuffer.GetRawObject());
                }
                if (m_InputAddr == IntPtr.Zero || m_OutputAddr == IntPtr.Zero)
                {
                    Status = "ML: 버퍼 주소 실패";
                    Close();
                    return false;
                }
                Ready = true;
                Status = "ML OK DeepLab";
                return true;
            }
            catch (Exception e)
            {
                Status = "ML ERR init " + ShortError(e);
                Close();
                return false;
            }
#else
            Status = "ML: 퀘스트 실기에서만 동작";
            return false;
#endif
        }

#if UNITY_ANDROID && !UNITY_EDITOR
        private static AndroidJavaObject AllocateDirect(int bytes)
        {
            using (var bbClass = new AndroidJavaClass("java.nio.ByteBuffer"))
            using (var orderClass = new AndroidJavaClass("java.nio.ByteOrder"))
            using (var nativeOrder = orderClass.CallStatic<AndroidJavaObject>("nativeOrder"))
            {
                var buffer = bbClass.CallStatic<AndroidJavaObject>(
                    "allocateDirect", bytes);
                buffer.Call<AndroidJavaObject>("order", nativeOrder);
                return buffer;
            }
        }
#endif

        // Worker thread. Converts one YUV_420_888 frame to the model's
        // RGB float input (squashed to square, so the mask maps back
        // onto the same frame coordinates), runs inference and stores
        // the person mask. Planes are copied by the caller, so the
        // camera thread never races this.
        public bool Run(byte[] yPlane, int yStride,
            byte[] uPlane, int uStride, int uPixelStride,
            byte[] vPlane, int vStride, int vPixelStride,
            int width, int height)
        {
            if (!Ready || yPlane == null || uPlane == null || vPlane == null ||
                width <= 0 || height <= 0)
                return false;
            try
            {
                ConvertYuvToRgb(yPlane, yStride, uPlane, uStride, uPixelStride,
                    vPlane, vStride, vPixelStride, width, height);
#if UNITY_ANDROID && !UNITY_EDITOR
                if (!s_ThreadAttached)
                {
                    AndroidJNI.AttachCurrentThread();
                    s_ThreadAttached = true;
                }
                Marshal.Copy(m_Input, 0, m_InputAddr, m_Input.Length);
                m_InputBuffer.Call<AndroidJavaObject>("rewind");
                m_OutputBuffer.Call<AndroidJavaObject>("rewind");
                var sw = Stopwatch.StartNew();
                m_Interpreter.Call("run", m_InputBuffer, m_OutputBuffer);
                sw.Stop();
                LastInferenceMs = (float)sw.Elapsed.TotalMilliseconds;
                Marshal.Copy(m_OutputAddr, m_Output, 0, m_Output.Length);
#endif
                // DeepLab outputs per-class logits. Convert to a
                // person probability mask: sigmoid(person logit -
                // best other logit), so mask > 0.5 exactly when the
                // person class wins the argmax. Downstream threshold
                // stays > 0.5 as before.
                int person = 0;
                float max = float.MinValue;
                lock (m_MaskLock)
                {
                    for (int px = 0; px < m_Mask.Length; px++)
                    {
                        int baseIdx = px * Classes;
                        float personLogit = m_Output[baseIdx + PersonClass];
                        float bestOther = float.MinValue;
                        for (int c = 0; c < Classes; c++)
                        {
                            if (c == PersonClass) continue;
                            if (m_Output[baseIdx + c] > bestOther)
                                bestOther = m_Output[baseIdx + c];
                        }
                        float diff = personLogit - bestOther;
                        float prob = 1f / (1f + Mathf.Exp(-diff));
                        m_Mask[px] = prob;
                        if (prob > 0.5f) person++;
                        if (prob > max) max = prob;
                    }
                }
                MaskCoverage = person / (float)m_Mask.Length;
                MaskMax = max;
                InferenceCount++;
                LastMaskTicks = DateTime.UtcNow.Ticks;
                Status = $"ML OK n={InferenceCount} {LastInferenceMs:0}ms " +
                    $"mask={MaskCoverage * 100f:0.0}%";
                return true;
            }
            catch (Exception e)
            {
                Status = "ML ERR run " + ShortError(e);
                Ready = false;
                return false;
            }
        }

        private void ConvertYuvToRgb(byte[] yPlane, int yStride,
            byte[] uPlane, int uStride, int uPixelStride,
            byte[] vPlane, int vStride, int vPixelStride,
            int width, int height)
        {
            int idx = 0;
            for (int my = 0; my < InputSize; my++)
            {
                int sy = my * height / InputSize;
                int yRow = sy * yStride;
                int cRow = (sy / 2);
                for (int mx = 0; mx < InputSize; mx++)
                {
                    int sx = mx * width / InputSize;
                    float yv = 1.164f * (yPlane[yRow + sx] - 16);
                    float u = uPlane[cRow * uStride + (sx / 2) * uPixelStride] - 128;
                    float v = vPlane[cRow * vStride + (sx / 2) * vPixelStride] - 128;
                    // BT.601 limited range (Quest YUV_420_888), then
                    // DeepLab normalization to [-1, 1].
                    m_Input[idx++] = Mathf.Clamp01((yv + 1.596f * v) / 255f) * 2f - 1f;
                    m_Input[idx++] = Mathf.Clamp01(
                        (yv - 0.813f * v - 0.391f * u) / 255f) * 2f - 1f;
                    m_Input[idx++] = Mathf.Clamp01((yv + 2.018f * u) / 255f) * 2f - 1f;
                }
            }
        }

        // One short line for the HUD: exception type + first words,
        // never the full multi-line Java stack text (it buried the
        // panel in touchfx8 screenshots).
        private static string ShortError(Exception e)
        {
            string msg = (e.Message ?? "").Replace('\n', ' ').Replace('\r', ' ');
            if (msg.Contains("custom op")) return "custom-op";
            if (msg.Length > 42) msg = msg.Substring(0, 42);
            return e.GetType().Name + " " + msg;
        }

        // Main thread: copy the latest mask (257x257, row 0 = top).
        public bool CopyMask(float[] dst)
        {
            if (dst == null || dst.Length < m_Mask.Length) return false;
            lock (m_MaskLock) Array.Copy(m_Mask, dst, m_Mask.Length);
            return LastMaskTicks != 0;
        }

        public void Close()
        {
            Ready = false;
#if UNITY_ANDROID && !UNITY_EDITOR
            try { m_Interpreter?.Call("close"); } catch { }
            m_Interpreter?.Dispose();
            m_ModelBuffer?.Dispose();
            m_InputBuffer?.Dispose();
            m_OutputBuffer?.Dispose();
            m_Interpreter = null;
            m_ModelBuffer = null;
            m_InputBuffer = null;
            m_OutputBuffer = null;
            m_InputAddr = IntPtr.Zero;
            m_OutputAddr = IntPtr.Zero;
#endif
        }
    }
}
