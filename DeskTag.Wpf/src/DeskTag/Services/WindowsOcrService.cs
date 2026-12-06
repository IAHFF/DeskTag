using System.Diagnostics;
using System.Drawing;
using System.Drawing.Drawing2D;
using System.Drawing.Imaging;
using System.IO;
using System.Runtime.InteropServices;
using System.Text;
using System.Text.RegularExpressions;

namespace DeskTag.Services;

/// <summary>
/// Windows 10/11 原生离线 OCR 服务（轻量零依赖 WinRT COM 直连实现）：
/// 直接通过 combase.dll + WinRT COM vtable 调用系统内置 Windows.Media.Ocr.OcrEngine，
/// 彻底摆脱 24.3 MB 的 Microsoft.Windows.SDK.NET.dll 投影包，将主程序体积重新压缩到 500 KB 级别；
/// 同时直接锁定 GDI+ Bitmap 像素写入 SoftwareBitmap（省去 PNG 编解码开销）并自动兼容 4K 超大图缩放。
/// </summary>
public static partial class WindowsOcrService
{
    private const int RoInitMultithreaded = 1;
    private const int RpcEChangedMode = unchecked((int)0x80010106);

    private const int BitmapPixelFormatBgra8 = 87;
    private const int BitmapAlphaModePremultiplied = 0;
    private const int BitmapBufferAccessModeWrite = 2;

    private const int AsyncStatusStarted = 0;
    private const int AsyncStatusCompleted = 1;
    private const int AsyncStatusCanceled = 2;
    private const int AsyncStatusError = 3;

    // 所有 WinRT 接口 IID 均从 Windows 系统 WinMetadata 实测校验
    private static readonly Guid IidOcrEngineStatics = new("5bffa85a-3384-3540-9940-699120d428a8");
    private static readonly Guid IidLanguageFactory = new("9b0252ac-0c27-44f8-b792-9793fb66c63e");
    private static readonly Guid IidSoftwareBitmapFactory = new("c99feb69-2d62-4d47-a6b3-4fdb6a07fdf8");
    private static readonly Guid IidMemoryBuffer = new("fbc4dd2a-245b-11e4-af98-689423260cf8");
    private static readonly Guid IidMemoryBufferByteAccess = new("5b0d3235-4dba-4d44-865e-8f1d0e4fd04d");
    private static readonly Guid IidClosable = new("30d5a829-7fa4-4026-83bb-d75bae4ea99e");
    private static readonly Guid IidAsyncInfo = new("00000036-0000-0000-c000-000000000046");

    [StructLayout(LayoutKind.Sequential)]
    private struct BitmapPlaneDescription
    {
        public int StartIndex;
        public int Width;
        public int Height;
        public int Stride;
    }

    [DllImport("combase.dll", ExactSpelling = true)]
    private static extern int RoInitialize(int initType);

    [DllImport("combase.dll", ExactSpelling = true)]
    private static extern void RoUninitialize();

    [DllImport("combase.dll", ExactSpelling = true)]
    private static extern int RoGetActivationFactory(IntPtr activatableClassId, ref Guid iid, out IntPtr factory);

    [DllImport("combase.dll", ExactSpelling = true, CharSet = CharSet.Unicode)]
    private static extern int WindowsCreateString(string sourceString, uint length, out IntPtr hstring);

    [DllImport("combase.dll", ExactSpelling = true)]
    private static extern int WindowsDeleteString(IntPtr hstring);

    [DllImport("combase.dll", ExactSpelling = true)]
    private static extern IntPtr WindowsGetStringRawBuffer(IntPtr hstring, out uint length);

    /// <summary>对内存中的 Bitmap 截图执行 Windows 原生 OCR 识别。</summary>
    public static Task<(bool Ok, string Text, string? Error)> RecognizeBitmapAsync(Bitmap bitmap, string preferredLang = "auto")
    {
        if (bitmap is null)
        {
            return Task.FromResult<(bool, string, string?)>((false, string.Empty, "截图内容为空"));
        }

        // 先克隆为独立 32bppPArgb 位图，避免调用方在后台线程识别前释放原图或遇非标准像素格式
        Bitmap? cloned = null;
        try
        {
            cloned = CloneAsPremultipliedBgra(bitmap, maxDimension: 0);
        }
        catch (Exception ex)
        {
            return Task.FromResult<(bool, string, string?)>((false, string.Empty, $"OCR 图像预处理失败：{ex.Message}"));
        }

        return Task.Run<(bool, string, string?)>(() =>
        {
            using Bitmap work = cloned;
            return RecognizeBitmapCore(work, preferredLang);
        });
    }

    /// <summary>对本地图片文件执行 Windows 原生 OCR 识别（以只读共享流加载，不锁原文件）。</summary>
    public static Task<(bool Ok, string Text, string? Error)> RecognizeImageFileAsync(string imagePath, string preferredLang = "auto")
    {
        if (string.IsNullOrWhiteSpace(imagePath) || !File.Exists(imagePath))
        {
            return Task.FromResult<(bool, string, string?)>((false, string.Empty, "图片文件不存在"));
        }

        return Task.Run<(bool, string, string?)>(() =>
        {
            try
            {
                using var fs = new FileStream(imagePath, FileMode.Open, FileAccess.Read, FileShare.ReadWrite);
                using var loaded = new Bitmap(fs);
                using Bitmap normalized = CloneAsPremultipliedBgra(loaded, maxDimension: 0);
                return RecognizeBitmapCore(normalized, preferredLang);
            }
            catch (Exception ex)
            {
                return (false, string.Empty, $"图片 OCR 识别失败：{ex.Message}");
            }
        });
    }

    /// <summary>列出当前 Windows 系统已安装的可用 OCR 语言包。</summary>
    public static unsafe List<(string Tag, string DisplayName)> GetAvailableOcrLanguages()
    {
        var list = new List<(string, string)> { ("auto", "自动（跟随系统语言）") };
        bool needUninit = BeginWinRtScope();
        IntPtr statics = IntPtr.Zero;
        IntPtr langsVec = IntPtr.Zero;
        try
        {
            if (GetActivationFactory("Windows.Media.Ocr.OcrEngine", IidOcrEngineStatics, out statics) < 0 || statics == IntPtr.Zero)
            {
                return list;
            }

            // IOcrEngineStatics slot 7: get_AvailableRecognizerLanguages
            int hr = ((delegate* unmanaged[Stdcall]<IntPtr, out IntPtr, int>)GetVtableSlot(statics, 7))(statics, out langsVec);
            if (hr < 0 || langsVec == IntPtr.Zero) return list;

            uint count = GetVectorViewSize(langsVec);
            for (uint i = 0; i < count; i++)
            {
                IntPtr langPtr = GetVectorViewAt(langsVec, i);
                if (langPtr == IntPtr.Zero) continue;
                try
                {
                    string tag = ReadLanguageStringProp(langPtr, slot: 6);
                    string displayName = ReadLanguageStringProp(langPtr, slot: 7);
                    if (!string.IsNullOrWhiteSpace(tag))
                    {
                        string label = string.IsNullOrWhiteSpace(displayName) ? tag : $"{displayName} ({tag})";
                        list.Add((tag, label));
                    }
                }
                finally
                {
                    SafeRelease(ref langPtr);
                }
            }
        }
        catch
        {
            // 系统不支持 WinRT OCR 时优雅降级为仅显示自动项
        }
        finally
        {
            SafeRelease(ref langsVec);
            SafeRelease(ref statics);
            if (needUninit) RoUninitialize();
        }
        return list;
    }

    private static unsafe (bool Ok, string Text, string? Error) RecognizeBitmapCore(Bitmap source, string preferredLang)
    {
        bool needUninit = BeginWinRtScope();
        IntPtr ocrStatics = IntPtr.Zero;
        IntPtr engine = IntPtr.Zero;
        IntPtr softwareBitmap = IntPtr.Zero;
        IntPtr asyncOp = IntPtr.Zero;
        IntPtr asyncInfo = IntPtr.Zero;
        IntPtr ocrResult = IntPtr.Zero;
        IntPtr linesVec = IntPtr.Zero;
        Bitmap? resized = null;

        try
        {
            int hr = GetActivationFactory("Windows.Media.Ocr.OcrEngine", IidOcrEngineStatics, out ocrStatics);
            if (hr < 0 || ocrStatics == IntPtr.Zero)
            {
                return (false, string.Empty, "当前 Windows 系统不支持原生 OCR 引擎（需要 Windows 10 1809 及以上版本）。");
            }

            // 1. 校验并适配系统 OCR 最大分辨率上限（通常为 2600px，避免 4K 全屏截图超限报错）
            int maxDim = 2600;
            if (((delegate* unmanaged[Stdcall]<IntPtr, out uint, int>)GetVtableSlot(ocrStatics, 6))(ocrStatics, out uint reportedMax) >= 0 &&
                reportedMax >= 256)
            {
                maxDim = (int)Math.Min(reportedMax, int.MaxValue);
            }

            Bitmap effectiveBitmap = source;
            if (source.Width > maxDim || source.Height > maxDim)
            {
                resized = CloneAsPremultipliedBgra(source, maxDim);
                effectiveBitmap = resized;
            }

            // 2. 创建目标语言的 OcrEngine 实例
            engine = CreateEngine(ocrStatics, preferredLang);
            if (engine == IntPtr.Zero)
            {
                return (false, string.Empty, "未检测到可用的 Windows OCR 语言包，请在 Windows「设置 → 时间和语言 → 语言」中安装中文或英语语言包。");
            }

            // 3. 将 GDI+ Bitmap 像素直接拷贝为 WinRT SoftwareBitmap (Bgra8 + Premultiplied)
            softwareBitmap = CreateSoftwareBitmapFromGdi(effectiveBitmap);

            // 4. 调用 IOcrEngine.RecognizeAsync (slot 6) 并轮询 IAsyncInfo 等待完成
            hr = ((delegate* unmanaged[Stdcall]<IntPtr, IntPtr, out IntPtr, int>)GetVtableSlot(engine, 6))(engine, softwareBitmap, out asyncOp);
            ThrowIfFailed(hr, "启动 Windows OCR 识别失败");

            hr = QueryInterface(asyncOp, IidAsyncInfo, out asyncInfo);
            ThrowIfFailed(hr, "查询 OCR 异步状态接口失败");

            var sw = Stopwatch.StartNew();
            int status = AsyncStatusStarted;
            while (status == AsyncStatusStarted)
            {
                hr = ((delegate* unmanaged[Stdcall]<IntPtr, out int, int>)GetVtableSlot(asyncInfo, 7))(asyncInfo, out status);
                ThrowIfFailed(hr, "读取 OCR 异步状态失败");
                if (status != AsyncStatusStarted) break;

                if (sw.ElapsedMilliseconds > 15000)
                {
                    ((delegate* unmanaged[Stdcall]<IntPtr, int>)GetVtableSlot(asyncInfo, 9))(asyncInfo); // Cancel
                    return (false, string.Empty, "Windows OCR 识别超时，请尝试缩小截图区域后重试。");
                }
                Thread.Sleep(4);
            }

            if (status == AsyncStatusCanceled)
            {
                return (false, string.Empty, "OCR 识别已取消");
            }
            if (status == AsyncStatusError)
            {
                ((delegate* unmanaged[Stdcall]<IntPtr, out int, int>)GetVtableSlot(asyncInfo, 8))(asyncInfo, out int errHr);
                ThrowIfFailed(errHr, "Windows OCR 引擎返回错误");
            }

            // IAsyncOperation<OcrResult> slot 8: GetResults
            hr = ((delegate* unmanaged[Stdcall]<IntPtr, out IntPtr, int>)GetVtableSlot(asyncOp, 8))(asyncOp, out ocrResult);
            ThrowIfFailed(hr, "读取 OCR 识别结果失败");

            // IAsyncInfo slot 10: Close
            ((delegate* unmanaged[Stdcall]<IntPtr, int>)GetVtableSlot(asyncInfo, 10))(asyncInfo);

            // 5. 遍历 IOcrResult.get_Lines (slot 6) -> IOcrLine.get_Text (slot 7)
            hr = ((delegate* unmanaged[Stdcall]<IntPtr, out IntPtr, int>)GetVtableSlot(ocrResult, 6))(ocrResult, out linesVec);
            ThrowIfFailed(hr, "读取 OCR 文本行失败");

            uint lineCount = GetVectorViewSize(linesVec);
            if (lineCount == 0)
            {
                return (true, string.Empty, null);
            }

            var sb = new StringBuilder();
            for (uint i = 0; i < lineCount; i++)
            {
                IntPtr linePtr = GetVectorViewAt(linesVec, i);
                if (linePtr == IntPtr.Zero) continue;
                try
                {
                    if (((delegate* unmanaged[Stdcall]<IntPtr, out IntPtr, int>)GetVtableSlot(linePtr, 7))(linePtr, out IntPtr hText) >= 0)
                    {
                        string rawLine = ReadAndDeleteHString(hText);
                        string cleaned = CleanOcrLine(rawLine);
                        if (!string.IsNullOrWhiteSpace(cleaned))
                        {
                            if (sb.Length > 0) sb.AppendLine();
                            sb.Append(cleaned);
                        }
                    }
                }
                finally
                {
                    SafeRelease(ref linePtr);
                }
            }

            return (true, sb.ToString().Trim(), null);
        }
        catch (Exception ex)
        {
            return (false, string.Empty, $"OCR 识别失败：{ex.Message}");
        }
        finally
        {
            resized?.Dispose();
            SafeRelease(ref linesVec);
            SafeRelease(ref ocrResult);
            SafeRelease(ref asyncInfo);
            SafeRelease(ref asyncOp);
            CloseAndRelease(ref softwareBitmap);
            SafeRelease(ref engine);
            SafeRelease(ref ocrStatics);
            if (needUninit) RoUninitialize();
        }
    }

    private static unsafe IntPtr CreateEngine(IntPtr ocrStatics, string preferredLang)
    {
        // 1. 优先尝试用户显式指定的 OCR 语言
        if (!string.IsNullOrWhiteSpace(preferredLang) &&
            !string.Equals(preferredLang, "auto", StringComparison.OrdinalIgnoreCase))
        {
            IntPtr explicitEngine = TryCreateEngineByLanguageTag(ocrStatics, preferredLang);
            if (explicitEngine != IntPtr.Zero) return explicitEngine;
        }

        // 2. 尝试跟随用户系统首选语言创建（IOcrEngineStatics slot 10: TryCreateFromUserProfileLanguages）
        if (((delegate* unmanaged[Stdcall]<IntPtr, out IntPtr, int>)GetVtableSlot(ocrStatics, 10))(ocrStatics, out IntPtr profileEngine) >= 0 &&
            profileEngine != IntPtr.Zero)
        {
            return profileEngine;
        }

        // 3. 回退到任意已安装语言包（优先中文 → 英语 → 首个可用）
        IntPtr langsVec = IntPtr.Zero;
        IntPtr chosenLang = IntPtr.Zero;
        try
        {
            if (((delegate* unmanaged[Stdcall]<IntPtr, out IntPtr, int>)GetVtableSlot(ocrStatics, 7))(ocrStatics, out langsVec) < 0 ||
                langsVec == IntPtr.Zero)
            {
                return IntPtr.Zero;
            }

            uint count = GetVectorViewSize(langsVec);
            int bestScore = -1;
            for (uint i = 0; i < count; i++)
            {
                IntPtr candidate = GetVectorViewAt(langsVec, i);
                if (candidate == IntPtr.Zero) continue;

                string tag = ReadLanguageStringProp(candidate, slot: 6);
                int score = tag.StartsWith("zh", StringComparison.OrdinalIgnoreCase) ? 3
                    : tag.StartsWith("en", StringComparison.OrdinalIgnoreCase) ? 2
                    : 1;

                if (score > bestScore)
                {
                    SafeRelease(ref chosenLang);
                    chosenLang = candidate;
                    bestScore = score;
                }
                else
                {
                    SafeRelease(ref candidate);
                }
            }

            if (chosenLang != IntPtr.Zero &&
                ((delegate* unmanaged[Stdcall]<IntPtr, IntPtr, out IntPtr, int>)GetVtableSlot(ocrStatics, 9))(ocrStatics, chosenLang, out IntPtr fallbackEngine) >= 0)
            {
                return fallbackEngine;
            }
        }
        finally
        {
            SafeRelease(ref chosenLang);
            SafeRelease(ref langsVec);
        }

        return IntPtr.Zero;
    }

    private static unsafe IntPtr TryCreateEngineByLanguageTag(IntPtr ocrStatics, string languageTag)
    {
        IntPtr langFactory = IntPtr.Zero;
        IntPtr hTag = IntPtr.Zero;
        IntPtr langPtr = IntPtr.Zero;
        try
        {
            if (GetActivationFactory("Windows.Globalization.Language", IidLanguageFactory, out langFactory) < 0 || langFactory == IntPtr.Zero)
            {
                return IntPtr.Zero;
            }

            hTag = CreateHString(languageTag);
            // ILanguageFactory slot 6: CreateLanguage
            if (((delegate* unmanaged[Stdcall]<IntPtr, IntPtr, out IntPtr, int>)GetVtableSlot(langFactory, 6))(langFactory, hTag, out langPtr) < 0 ||
                langPtr == IntPtr.Zero)
            {
                return IntPtr.Zero;
            }

            // IOcrEngineStatics slot 8: IsLanguageSupported
            if (((delegate* unmanaged[Stdcall]<IntPtr, IntPtr, out byte, int>)GetVtableSlot(ocrStatics, 8))(ocrStatics, langPtr, out byte supported) < 0 ||
                supported == 0)
            {
                return IntPtr.Zero;
            }

            // IOcrEngineStatics slot 9: TryCreateFromLanguage
            if (((delegate* unmanaged[Stdcall]<IntPtr, IntPtr, out IntPtr, int>)GetVtableSlot(ocrStatics, 9))(ocrStatics, langPtr, out IntPtr engine) >= 0)
            {
                return engine;
            }
            return IntPtr.Zero;
        }
        finally
        {
            SafeRelease(ref langPtr);
            if (hTag != IntPtr.Zero) WindowsDeleteString(hTag);
            SafeRelease(ref langFactory);
        }
    }

    private static unsafe IntPtr CreateSoftwareBitmapFromGdi(Bitmap bitmap)
    {
        IntPtr factory = IntPtr.Zero;
        IntPtr softwareBitmap = IntPtr.Zero;
        IntPtr bitmapBuffer = IntPtr.Zero;
        IntPtr memBuffer = IntPtr.Zero;
        IntPtr memRef = IntPtr.Zero;
        IntPtr byteAccess = IntPtr.Zero;

        BitmapData? bmpData = null;
        try
        {
            int hr = GetActivationFactory("Windows.Graphics.Imaging.SoftwareBitmap", IidSoftwareBitmapFactory, out factory);
            ThrowIfFailed(hr, "获取 SoftwareBitmap 工厂失败");

            // ISoftwareBitmapFactory slot 7: CreateWithAlpha(Bgra8, width, height, Premultiplied)
            hr = ((delegate* unmanaged[Stdcall]<IntPtr, int, int, int, int, out IntPtr, int>)GetVtableSlot(factory, 7))(
                factory,
                BitmapPixelFormatBgra8,
                bitmap.Width,
                bitmap.Height,
                BitmapAlphaModePremultiplied,
                out softwareBitmap);
            ThrowIfFailed(hr, "创建 SoftwareBitmap 失败");

            // ISoftwareBitmap slot 15: LockBuffer(Write)
            hr = ((delegate* unmanaged[Stdcall]<IntPtr, int, out IntPtr, int>)GetVtableSlot(softwareBitmap, 15))(
                softwareBitmap,
                BitmapBufferAccessModeWrite,
                out bitmapBuffer);
            ThrowIfFailed(hr, "锁定 SoftwareBitmap 像素缓冲失败");

            // IBitmapBuffer slot 7: GetPlaneDescription(0)
            hr = ((delegate* unmanaged[Stdcall]<IntPtr, int, out BitmapPlaneDescription, int>)GetVtableSlot(bitmapBuffer, 7))(
                bitmapBuffer,
                0,
                out BitmapPlaneDescription plane);
            ThrowIfFailed(hr, "获取位图平面布局失败");

            hr = QueryInterface(bitmapBuffer, IidMemoryBuffer, out memBuffer);
            ThrowIfFailed(hr, "查询 IMemoryBuffer 失败");

            // IMemoryBuffer slot 6: CreateReference
            hr = ((delegate* unmanaged[Stdcall]<IntPtr, out IntPtr, int>)GetVtableSlot(memBuffer, 6))(memBuffer, out memRef);
            ThrowIfFailed(hr, "创建内存缓冲引用失败");

            hr = QueryInterface(memRef, IidMemoryBufferByteAccess, out byteAccess);
            ThrowIfFailed(hr, "查询 IMemoryBufferByteAccess 失败");

            // IMemoryBufferByteAccess (继承 IUnknown) slot 3: GetBuffer
            hr = ((delegate* unmanaged[Stdcall]<IntPtr, out IntPtr, out uint, int>)GetVtableSlot(byteAccess, 3))(
                byteAccess,
                out IntPtr dstPtr,
                out uint capacity);
            ThrowIfFailed(hr, "获取像素原生指针失败");

            var rect = new Rectangle(0, 0, bitmap.Width, bitmap.Height);
            bmpData = bitmap.LockBits(rect, ImageLockMode.ReadOnly, PixelFormat.Format32bppPArgb);

            int rowBytes = bitmap.Width * 4;
            long requiredBytes = plane.StartIndex + (long)(bitmap.Height - 1) * plane.Stride + rowBytes;
            if (dstPtr == IntPtr.Zero || requiredBytes > capacity)
            {
                throw new InvalidOperationException("SoftwareBitmap 像素缓冲区大小不足");
            }

            byte* srcBase = (byte*)bmpData.Scan0;
            byte* dstBase = (byte*)dstPtr + plane.StartIndex;
            for (int y = 0; y < bitmap.Height; y++)
            {
                Buffer.MemoryCopy(
                    srcBase + (long)y * bmpData.Stride,
                    dstBase + (long)y * plane.Stride,
                    rowBytes,
                    rowBytes);
            }

            // 必须先关闭引用与像素锁，SoftwareBitmap 才能进入可读状态供 OcrEngine 识别
            IntPtr result = softwareBitmap;
            softwareBitmap = IntPtr.Zero;
            return result;
        }
        catch
        {
            CloseAndRelease(ref softwareBitmap);
            throw;
        }
        finally
        {
            if (bmpData is not null)
            {
                bitmap.UnlockBits(bmpData);
            }
            SafeRelease(ref byteAccess);
            CloseAndRelease(ref memRef);
            SafeRelease(ref memBuffer);
            CloseAndRelease(ref bitmapBuffer);
            SafeRelease(ref factory);
        }
    }

    private static Bitmap CloneAsPremultipliedBgra(Bitmap source, int maxDimension)
    {
        int targetW = Math.Max(1, source.Width);
        int targetH = Math.Max(1, source.Height);

        if (maxDimension > 0 && (targetW > maxDimension || targetH > maxDimension))
        {
            double ratio = Math.Min((double)maxDimension / targetW, (double)maxDimension / targetH);
            targetW = Math.Max(1, (int)Math.Round(targetW * ratio));
            targetH = Math.Max(1, (int)Math.Round(targetH * ratio));
        }

        var dst = new Bitmap(targetW, targetH, PixelFormat.Format32bppPArgb);
        using Graphics g = Graphics.FromImage(dst);
        g.CompositingMode = CompositingMode.SourceCopy;
        g.InterpolationMode = InterpolationMode.HighQualityBicubic;
        g.PixelOffsetMode = PixelOffsetMode.HighQuality;
        g.DrawImage(source, new Rectangle(0, 0, targetW, targetH), new Rectangle(0, 0, source.Width, source.Height), GraphicsUnit.Pixel);
        return dst;
    }

    #region WinRT COM 轻量基础设施

    private static bool BeginWinRtScope()
    {
        int hr = RoInitialize(RoInitMultithreaded);
        // S_OK (0) 或 S_FALSE (1) 表示当前线程由本次调用初始化了 WinRT，退出时需配对 RoUninitialize；
        // RPC_E_CHANGED_MODE 表示线程已在 STA 模式初始化（如 WPF UI 线程），可安全复用而无需反初始化。
        if (hr == 0 || hr == 1) return true;
        if (hr == RpcEChangedMode) return false;
        return false;
    }

    private static int GetActivationFactory(string className, Guid iid, out IntPtr factory)
    {
        IntPtr hClass = CreateHString(className);
        try
        {
            Guid localIid = iid;
            return RoGetActivationFactory(hClass, ref localIid, out factory);
        }
        finally
        {
            if (hClass != IntPtr.Zero) WindowsDeleteString(hClass);
        }
    }

    private static IntPtr CreateHString(string value)
    {
        int hr = WindowsCreateString(value, (uint)value.Length, out IntPtr hstring);
        ThrowIfFailed(hr, "创建 WinRT HSTRING 失败");
        return hstring;
    }

    private static string ReadAndDeleteHString(IntPtr hstring)
    {
        if (hstring == IntPtr.Zero) return string.Empty;
        try
        {
            IntPtr buf = WindowsGetStringRawBuffer(hstring, out uint len);
            if (buf == IntPtr.Zero || len == 0) return string.Empty;
            return Marshal.PtrToStringUni(buf, (int)len) ?? string.Empty;
        }
        finally
        {
            WindowsDeleteString(hstring);
        }
    }

    private static unsafe string ReadLanguageStringProp(IntPtr langPtr, int slot)
    {
        if (((delegate* unmanaged[Stdcall]<IntPtr, out IntPtr, int>)GetVtableSlot(langPtr, slot))(langPtr, out IntPtr hstr) >= 0)
        {
            return ReadAndDeleteHString(hstr);
        }
        return string.Empty;
    }

    private static unsafe uint GetVectorViewSize(IntPtr vectorView)
    {
        // IVectorView<T> (继承 IInspectable) slot 7: get_Size
        return ((delegate* unmanaged[Stdcall]<IntPtr, out uint, int>)GetVtableSlot(vectorView, 7))(vectorView, out uint size) >= 0
            ? size
            : 0u;
    }

    private static unsafe IntPtr GetVectorViewAt(IntPtr vectorView, uint index)
    {
        // IVectorView<T> (继承 IInspectable) slot 6: GetAt
        return ((delegate* unmanaged[Stdcall]<IntPtr, uint, out IntPtr, int>)GetVtableSlot(vectorView, 6))(vectorView, index, out IntPtr item) >= 0
            ? item
            : IntPtr.Zero;
    }

    private static unsafe IntPtr GetVtableSlot(IntPtr comPtr, int slotIndex)
    {
        IntPtr* vtable = *(IntPtr**)comPtr;
        return vtable[slotIndex];
    }

    private static int QueryInterface(IntPtr comPtr, Guid iid, out IntPtr ppv)
    {
        Guid localIid = iid;
        return Marshal.QueryInterface(comPtr, ref localIid, out ppv);
    }

    private static void SafeRelease(ref IntPtr ptr)
    {
        if (ptr != IntPtr.Zero)
        {
            Marshal.Release(ptr);
            ptr = IntPtr.Zero;
        }
    }

    private static unsafe void CloseAndRelease(ref IntPtr ptr)
    {
        if (ptr == IntPtr.Zero) return;
        if (QueryInterface(ptr, IidClosable, out IntPtr closable) >= 0 && closable != IntPtr.Zero)
        {
            try
            {
                // IClosable slot 6: Close()
                ((delegate* unmanaged[Stdcall]<IntPtr, int>)GetVtableSlot(closable, 6))(closable);
            }
            catch { }
            finally
            {
                Marshal.Release(closable);
            }
        }
        SafeRelease(ref ptr);
    }

    private static void ThrowIfFailed(int hr, string context)
    {
        if (hr < 0)
        {
            Exception? comEx = Marshal.GetExceptionForHR(hr);
            throw new InvalidOperationException($"{context} (0x{hr:X8}：{(comEx?.Message ?? "未知错误")})");
        }
    }

    #endregion

    /// <summary>清理 Windows OCR 在中文字符间插入的多余空格，同时完整保留英文与代码之间的空格。</summary>
    public static string CleanOcrLine(string line)
    {
        if (string.IsNullOrWhiteSpace(line)) return string.Empty;
        string s = CjkSpaceRegex().Replace(line.Trim(), "$1$2");
        // 连续重复应用一次以处理 3 个及以上连续汉字（正则重叠匹配）
        s = CjkSpaceRegex().Replace(s, "$1$2");
        return s;
    }

    [GeneratedRegex(@"([\u4e00-\u9fff\u3000-\u303f\uff00-\uffef])\s+([\u4e00-\u9fff\u3000-\u303f\uff00-\uffef])")]
    private static partial Regex CjkSpaceRegex();
}
