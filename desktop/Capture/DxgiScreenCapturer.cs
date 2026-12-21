using System;
using System.Runtime.InteropServices;
using System.Threading.Tasks;
using Vortice.Direct3D;
using Vortice.Direct3D11;
using Vortice.DXGI;

namespace SecondScreen.Desktop.Capture;

public sealed class DxgiScreenCapturer : IDisposable
{
    private ID3D11Device? _device;
    private ID3D11DeviceContext? _context;
    private IDXGIOutputDuplication? _duplication;
    private ID3D11Texture2D? _stagingTexture;
    private uint _stagingWidth;
    private uint _stagingHeight;
    private Format _stagingFormat;

    private byte[]? _lastBgra;
    private byte[]? _pointerShapeBuffer;
    private byte[]? _cursorBackupBuffer;
    private OutduplPointerShapeInfo _pointerShapeInfo;
    private int _pointerX;
    private int _pointerY;
    private bool _pointerVisible;
    private bool _hasPointerShape;
    private bool _hasFrame;

    // Cached scaling lookup tables (avoids per-frame heap allocations)
    private int[]? _mapX;
    private int[]? _mapY;
    private int _cachedSrcW, _cachedSrcH, _cachedDstW, _cachedDstH;

    public int SourceWidth { get; private set; }
    public int SourceHeight { get; private set; }
    public string DeviceName { get; private set; } = "";
    public string AdapterDescription { get; private set; } = "";

    public bool Initialize(string? targetDisplayDeviceName)
    {
        Dispose();

        using var factory = DXGI.CreateDXGIFactory1<IDXGIFactory1>();

        IDXGIAdapter1? chosenAdapter = null;
        IDXGIOutput1? chosenOutput = null;

        for (uint a = 0; factory.EnumAdapters1(a, out var adapter).Success; a++)
        {
            for (uint o = 0; adapter.EnumOutputs(o, out var output).Success; o++)
            {
                var desc = output.Description;
                bool matches = !string.IsNullOrEmpty(targetDisplayDeviceName) &&
                               desc.DeviceName.Equals(targetDisplayDeviceName, StringComparison.OrdinalIgnoreCase);

                if (matches || (chosenOutput == null && desc.AttachedToDesktop))
                {
                    chosenOutput?.Dispose();
                    if (chosenAdapter != null && !ReferenceEquals(chosenAdapter, adapter))
                        chosenAdapter.Dispose();

                    chosenAdapter = adapter;
                    chosenOutput = output.QueryInterface<IDXGIOutput1>();
                    DeviceName = desc.DeviceName;
                    AdapterDescription = adapter.Description1.Description;
                    SourceWidth = desc.DesktopCoordinates.Right - desc.DesktopCoordinates.Left;
                    SourceHeight = desc.DesktopCoordinates.Bottom - desc.DesktopCoordinates.Top;
                }

                output.Dispose();
                if (matches) break;
            }

            if (chosenOutput != null && !string.IsNullOrEmpty(targetDisplayDeviceName) &&
                DeviceName.Equals(targetDisplayDeviceName, StringComparison.OrdinalIgnoreCase))
            {
                break;
            }

            if (!ReferenceEquals(chosenAdapter, adapter))
                adapter.Dispose();
        }

        if (chosenAdapter == null || chosenOutput == null || SourceWidth <= 0 || SourceHeight <= 0)
        {
            chosenOutput?.Dispose();
            chosenAdapter?.Dispose();
            return false;
        }

        try
        {
            FeatureLevel[] levels = [FeatureLevel.Level_11_1, FeatureLevel.Level_11_0, FeatureLevel.Level_10_1, FeatureLevel.Level_10_0];
            D3D11.D3D11CreateDevice(
                chosenAdapter,
                DriverType.Unknown,
                DeviceCreationFlags.BgraSupport,
                levels,
                out _device,
                out _,
                out _context).CheckError();

            _duplication = chosenOutput.DuplicateOutput(_device);

            var duplDesc = _duplication.Description;
            if (duplDesc.ModeDescription.Width > 0 && duplDesc.ModeDescription.Height > 0)
            {
                int physW = (int)duplDesc.ModeDescription.Width;
                int physH = (int)duplDesc.ModeDescription.Height;
                if (duplDesc.Rotation is ModeRotation.Rotate90 or ModeRotation.Rotate270)
                {
                    (physW, physH) = (physH, physW);
                }
                SourceWidth = physW;
                SourceHeight = physH;
            }

            EnsureStagingTexture((uint)SourceWidth, (uint)SourceHeight, Format.B8G8R8A8_UNorm);
            _hasFrame = false;
            return true;
        }
        catch
        {
            Dispose();
            return false;
        }
        finally
        {
            chosenOutput.Dispose();
            chosenAdapter.Dispose();
        }
    }

    /// <summary>
    /// Captures the latest frame and writes NV12 data scaled to (targetWidth x targetHeight).
    /// Returns: 1 = frame written, 0 = no desktop change, -1 = access lost (reinit required).
    /// </summary>
    public int CaptureToNv12(byte[] nv12Dest, int targetWidth, int targetHeight, int timeoutMs, bool showCursor, bool forceOutput)
    {
        if (_duplication == null || _device == null || _context == null || _stagingTexture == null || _lastBgra == null)
            return -1;

        bool gotNewDesktop = false;
        bool pointerUpdated = false;

        var result = _duplication.AcquireNextFrame((uint)timeoutMs, out var frameInfo, out var desktopResource);
        if (result == Vortice.DXGI.ResultCode.WaitTimeout)
        {
            if (!forceOutput || !_hasFrame)
                return 0;
        }
        else if (result == Vortice.DXGI.ResultCode.AccessLost || result == Vortice.DXGI.ResultCode.InvalidCall || result.Failure)
        {
            return -1;
        }
        else
        {
            try
            {
                if (frameInfo.LastMouseUpdateTime != 0)
                {
                    _pointerX = frameInfo.PointerPosition.Position.X;
                    _pointerY = frameInfo.PointerPosition.Position.Y;
                    _pointerVisible = frameInfo.PointerPosition.Visible;
                    pointerUpdated = true;
                }

                if (frameInfo.PointerShapeBufferSize > 0)
                {
                    if (_pointerShapeBuffer == null || _pointerShapeBuffer.Length < frameInfo.PointerShapeBufferSize)
                        _pointerShapeBuffer = new byte[frameInfo.PointerShapeBufferSize];

                    unsafe
                    {
                        fixed (byte* pShape = _pointerShapeBuffer)
                        {
                            var shapeRes = _duplication.GetFramePointerShape(
                                frameInfo.PointerShapeBufferSize,
                                (IntPtr)pShape,
                                out _,
                                out _pointerShapeInfo);
                            if (shapeRes.Success)
                                _hasPointerShape = true;
                        }
                    }
                    pointerUpdated = true;
                }

                if (frameInfo.LastPresentTime != 0 || !_hasFrame)
                {
                    using var tex = desktopResource.QueryInterface<ID3D11Texture2D>();
                    var texDesc = tex.Description;
                    EnsureStagingTexture(texDesc.Width, texDesc.Height, texDesc.Format);
                    if (_stagingTexture != null && _lastBgra != null)
                    {
                        _context.CopyResource(_stagingTexture, tex);

                        var mapped = _context.Map(_stagingTexture, 0, MapMode.Read, Vortice.Direct3D11.MapFlags.None);
                        try
                        {
                            CopyMappedToBgra(mapped.DataPointer, (int)mapped.RowPitch, _lastBgra, SourceWidth, SourceHeight, _stagingFormat);
                            _hasFrame = true;
                            gotNewDesktop = true;
                        }
                        finally
                        {
                            _context.Unmap(_stagingTexture, 0);
                        }
                    }
                }
            }
            finally
            {
                desktopResource?.Dispose();
                try { _duplication.ReleaseFrame(); } catch { }
            }
        }

        if (!_hasFrame)
            return 0;

        if (!gotNewDesktop && !pointerUpdated && !forceOutput)
            return 0;

        // Composite cursor in-place using a tiny backup patch instead of copying the entire 8MB+ BGRA buffer
        bool drewCursor = false;
        int patchX = 0, patchY = 0, patchW = 0, patchH = 0;
        if (showCursor && _pointerVisible && _hasPointerShape && _pointerShapeBuffer != null)
        {
            drewCursor = TryBackupAndCompositeCursor(_lastBgra, SourceWidth, SourceHeight, out patchX, out patchY, out patchW, out patchH);
        }

        try
        {
            EnsureScaleTables(SourceWidth, SourceHeight, targetWidth, targetHeight);
            ConvertBgraToNv12(_lastBgra, SourceWidth, SourceHeight, nv12Dest, targetWidth, targetHeight, _mapX, _mapY);
        }
        finally
        {
            if (drewCursor)
            {
                RestoreCursorPatch(_lastBgra, SourceWidth, patchX, patchY, patchW, patchH);
            }
        }

        return 1;
    }

    private void EnsureStagingTexture(uint width, uint height, Format format)
    {
        if (_device == null || width == 0 || height == 0)
            return;

        if (_stagingTexture != null && _stagingWidth == width && _stagingHeight == height && _stagingFormat == format)
            return;

        _stagingTexture?.Dispose();
        var stagingDesc = new Texture2DDescription
        {
            Width = width,
            Height = height,
            MipLevels = 1,
            ArraySize = 1,
            Format = format,
            SampleDescription = new SampleDescription(1, 0),
            Usage = ResourceUsage.Staging,
            BindFlags = BindFlags.None,
            CPUAccessFlags = CpuAccessFlags.Read,
            MiscFlags = ResourceOptionFlags.None
        };
        _stagingTexture = _device.CreateTexture2D(stagingDesc);
        _stagingWidth = width;
        _stagingHeight = height;
        _stagingFormat = format;
        SourceWidth = (int)width;
        SourceHeight = (int)height;

        int bgraLen = SourceWidth * SourceHeight * 4;
        if (_lastBgra == null || _lastBgra.Length != bgraLen)
        {
            _lastBgra = new byte[bgraLen];
        }

        _mapX = null;
        _mapY = null;
    }

    private static unsafe void CopyMappedToBgra(IntPtr srcPtr, int rowPitch, byte[] dst, int width, int height, Format format)
    {
        int rowBytes = width * 4;
        fixed (byte* pDst = dst)
        {
            byte* pSrc = (byte*)srcPtr;
            if (format == Format.R10G10B10A2_UNorm)
            {
                for (int y = 0; y < height; y++)
                {
                    uint* srcRow = (uint*)(pSrc + (long)y * rowPitch);
                    byte* dstRow = pDst + (long)y * rowBytes;
                    for (int x = 0; x < width; x++)
                    {
                        uint px = srcRow[x];
                        byte r = (byte)((px & 0x3FFu) >> 2);
                        byte g = (byte)(((px >> 10) & 0x3FFu) >> 2);
                        byte b = (byte)(((px >> 20) & 0x3FFu) >> 2);
                        int idx = x << 2;
                        dstRow[idx] = b;
                        dstRow[idx + 1] = g;
                        dstRow[idx + 2] = r;
                        dstRow[idx + 3] = 255;
                    }
                }
            }
            else if (format == Format.R16G16B16A16_Float)
            {
                for (int y = 0; y < height; y++)
                {
                    ushort* srcRow = (ushort*)(pSrc + (long)y * rowPitch);
                    byte* dstRow = pDst + (long)y * rowBytes;
                    for (int x = 0; x < width; x++)
                    {
                        int srcIdx = x << 2;
                        float rLin = Math.Clamp((float)BitConverter.UInt16BitsToHalf(srcRow[srcIdx]), 0f, 1f);
                        float gLin = Math.Clamp((float)BitConverter.UInt16BitsToHalf(srcRow[srcIdx + 1]), 0f, 1f);
                        float bLin = Math.Clamp((float)BitConverter.UInt16BitsToHalf(srcRow[srcIdx + 2]), 0f, 1f);
                        int dstIdx = x << 2;
                        dstRow[dstIdx] = (byte)Math.Clamp((int)(MathF.Pow(bLin, 1f / 2.2f) * 255f + 0.5f), 0, 255);
                        dstRow[dstIdx + 1] = (byte)Math.Clamp((int)(MathF.Pow(gLin, 1f / 2.2f) * 255f + 0.5f), 0, 255);
                        dstRow[dstIdx + 2] = (byte)Math.Clamp((int)(MathF.Pow(rLin, 1f / 2.2f) * 255f + 0.5f), 0, 255);
                        dstRow[dstIdx + 3] = 255;
                    }
                }
            }
            else if (rowPitch == rowBytes)
            {
                long total = (long)rowBytes * height;
                Buffer.MemoryCopy(pSrc, pDst, total, total);
            }
            else
            {
                for (int y = 0; y < height; y++)
                {
                    Buffer.MemoryCopy(pSrc + (long)y * rowPitch, pDst + (long)y * rowBytes, rowBytes, rowBytes);
                }
            }
        }
    }

    private bool TryBackupAndCompositeCursor(byte[] bgra, int width, int height, out int x0, out int y0, out int w, out int h)
    {
        x0 = y0 = w = h = 0;
        if (_pointerShapeBuffer == null) return false;

        int shapeW = (int)_pointerShapeInfo.Width;
        int shapeH = (int)_pointerShapeInfo.Height;
        int pitch = (int)_pointerShapeInfo.Pitch;
        var type = (PointerShapeType)_pointerShapeInfo.Type;
        if (type == PointerShapeType.Monochrome) shapeH /= 2;
        if (shapeW <= 0 || shapeH <= 0 || pitch <= 0) return false;

        int startX = Math.Max(0, _pointerX);
        int startY = Math.Max(0, _pointerY);
        int endX = Math.Min(width, _pointerX + shapeW);
        int endY = Math.Min(height, _pointerY + shapeH);
        if (startX >= endX || startY >= endY) return false;

        x0 = startX;
        y0 = startY;
        w = endX - startX;
        h = endY - startY;

        int neededBytes = w * h * 4;
        if (_cursorBackupBuffer == null || _cursorBackupBuffer.Length < neededBytes)
            _cursorBackupBuffer = new byte[neededBytes];

        // Save underlying pixels before drawing cursor
        int patchRowBytes = w * 4;
        for (int row = 0; row < h; row++)
        {
            int srcOffset = ((y0 + row) * width + x0) * 4;
            Buffer.BlockCopy(bgra, srcOffset, _cursorBackupBuffer, row * patchRowBytes, patchRowBytes);
        }

        // Composite cursor directly onto the saved region
        for (int dstY = startY; dstY < endY; dstY++)
        {
            int row = dstY - _pointerY;
            for (int dstX = startX; dstX < endX; dstX++)
            {
                int col = dstX - _pointerX;
                int dstIdx = (dstY * width + dstX) * 4;

                if (type == PointerShapeType.Color)
                {
                    int srcIdx = row * pitch + col * 4;
                    if (srcIdx + 3 >= _pointerShapeBuffer.Length) continue;

                    byte sb = _pointerShapeBuffer[srcIdx];
                    byte sg = _pointerShapeBuffer[srcIdx + 1];
                    byte sr = _pointerShapeBuffer[srcIdx + 2];
                    byte sa = _pointerShapeBuffer[srcIdx + 3];
                    if (sa == 0) continue;

                    if (sa == 255)
                    {
                        bgra[dstIdx] = sb;
                        bgra[dstIdx + 1] = sg;
                        bgra[dstIdx + 2] = sr;
                    }
                    else
                    {
                        int invA = 255 - sa;
                        bgra[dstIdx] = (byte)((sb * sa + bgra[dstIdx] * invA) / 255);
                        bgra[dstIdx + 1] = (byte)((sg * sa + bgra[dstIdx + 1] * invA) / 255);
                        bgra[dstIdx + 2] = (byte)((sr * sa + bgra[dstIdx + 2] * invA) / 255);
                    }
                }
                else if (type == PointerShapeType.MaskedColor)
                {
                    int srcIdx = row * pitch + col * 4;
                    if (srcIdx + 3 >= _pointerShapeBuffer.Length) continue;

                    byte mask = _pointerShapeBuffer[srcIdx + 3];
                    if (mask == 0)
                    {
                        bgra[dstIdx] = _pointerShapeBuffer[srcIdx];
                        bgra[dstIdx + 1] = _pointerShapeBuffer[srcIdx + 1];
                        bgra[dstIdx + 2] = _pointerShapeBuffer[srcIdx + 2];
                    }
                    else
                    {
                        bgra[dstIdx] ^= _pointerShapeBuffer[srcIdx];
                        bgra[dstIdx + 1] ^= _pointerShapeBuffer[srcIdx + 1];
                        bgra[dstIdx + 2] ^= _pointerShapeBuffer[srcIdx + 2];
                    }
                }
                else if (type == PointerShapeType.Monochrome)
                {
                    int byteIdx = row * pitch + (col >> 3);
                    int xorIdx = (row + shapeH) * pitch + (col >> 3);
                    if (xorIdx >= _pointerShapeBuffer.Length) continue;

                    byte bit = (byte)(0x80 >> (col & 7));
                    bool andBit = (_pointerShapeBuffer[byteIdx] & bit) != 0;
                    bool xorBit = (_pointerShapeBuffer[xorIdx] & bit) != 0;

                    if (!andBit && !xorBit)
                    {
                        bgra[dstIdx] = 0; bgra[dstIdx + 1] = 0; bgra[dstIdx + 2] = 0;
                    }
                    else if (!andBit && xorBit)
                    {
                        bgra[dstIdx] = 255; bgra[dstIdx + 1] = 255; bgra[dstIdx + 2] = 255;
                    }
                    else if (andBit && xorBit)
                    {
                        bgra[dstIdx] ^= 255; bgra[dstIdx + 1] ^= 255; bgra[dstIdx + 2] ^= 255;
                    }
                }
            }
        }

        return true;
    }

    private void RestoreCursorPatch(byte[] bgra, int width, int x0, int y0, int w, int h)
    {
        if (_cursorBackupBuffer == null) return;
        int patchRowBytes = w * 4;
        for (int row = 0; row < h; row++)
        {
            int dstOffset = ((y0 + row) * width + x0) * 4;
            Buffer.BlockCopy(_cursorBackupBuffer, row * patchRowBytes, bgra, dstOffset, patchRowBytes);
        }
    }

    private void EnsureScaleTables(int srcW, int srcH, int dstW, int dstH)
    {
        if (srcW == dstW && srcH == dstH)
        {
            _mapX = null;
            _mapY = null;
            _cachedSrcW = srcW; _cachedSrcH = srcH; _cachedDstW = dstW; _cachedDstH = dstH;
            return;
        }

        if (_mapX != null && _mapY != null &&
            _cachedSrcW == srcW && _cachedSrcH == srcH && _cachedDstW == dstW && _cachedDstH == dstH)
        {
            return;
        }

        _mapX = new int[dstW];
        _mapY = new int[dstH];
        for (int x = 0; x < dstW; x++)
            _mapX[x] = (int)((long)x * srcW / dstW);
        for (int y = 0; y < dstH; y++)
            _mapY[y] = (int)((long)y * srcH / dstH);

        _cachedSrcW = srcW; _cachedSrcH = srcH; _cachedDstW = dstW; _cachedDstH = dstH;
    }

    /// <summary>
    /// Fast multi-threaded BT.601 studio-range BGRA -> NV12 conversion using coarse-strip
    /// parallelization and 64-bit/32-bit pixel loads with cached scaling maps.
    /// </summary>
    internal static unsafe void ConvertBgraToNv12(
        byte[] bgra, int srcW, int srcH,
        byte[] nv12, int dstW, int dstH,
        int[]? mapX, int[]? mapY)
    {
        int totalPairs = dstH >> 1;
        if (totalPairs <= 0 || dstW <= 0) return;

        int yPlaneSize = dstW * dstH;
        bool sameSize = mapX == null || mapY == null;
        int srcStride = srcW * 4;
        int workerCount = Math.Clamp(Environment.ProcessorCount, 1, totalPairs);
        int pairsPerWorker = (totalPairs + workerCount - 1) / workerCount;

        Parallel.For(0, workerCount, worker =>
        {
            int pairStart = worker * pairsPerWorker;
            int pairEnd = Math.Min(totalPairs, pairStart + pairsPerWorker);
            if (pairStart >= pairEnd) return;

            fixed (byte* pSrc = bgra)
            fixed (byte* pDst = nv12)
            fixed (int* pMapX = mapX)
            fixed (int* pMapY = mapY)
            {
                if (sameSize)
                {
                    for (int pair = pairStart; pair < pairEnd; pair++)
                    {
                        int y0 = pair << 1;
                        int y1 = y0 + 1;

                        ulong* srcRow0 = (ulong*)(pSrc + (long)y0 * srcStride);
                        ulong* srcRow1 = (ulong*)(pSrc + (long)y1 * srcStride);

                        byte* dstY0 = pDst + (long)y0 * dstW;
                        byte* dstY1 = pDst + (long)y1 * dstW;
                        byte* dstUV = pDst + yPlaneSize + (long)pair * dstW;

                        int pairCols = dstW >> 1;
                        for (int col = 0; col < pairCols; col++)
                        {
                            // Load 2 adjacent BGRA pixels (64 bits) per row in a single load
                            ulong px0 = srcRow0[col];
                            ulong px1 = srcRow1[col];

                            int b00 = (int)(px0 & 0xFF);
                            int g00 = (int)((px0 >> 8) & 0xFF);
                            int r00 = (int)((px0 >> 16) & 0xFF);

                            int b01 = (int)((px0 >> 32) & 0xFF);
                            int g01 = (int)((px0 >> 40) & 0xFF);
                            int r01 = (int)((px0 >> 48) & 0xFF);

                            int b10 = (int)(px1 & 0xFF);
                            int g10 = (int)((px1 >> 8) & 0xFF);
                            int r10 = (int)((px1 >> 16) & 0xFF);

                            int b11 = (int)((px1 >> 32) & 0xFF);
                            int g11 = (int)((px1 >> 40) & 0xFF);
                            int r11 = (int)((px1 >> 48) & 0xFF);

                            int x = col << 1;
                            dstY0[x]     = (byte)(((66 * r00 + 129 * g00 + 25 * b00 + 128) >> 8) + 16);
                            dstY0[x + 1] = (byte)(((66 * r01 + 129 * g01 + 25 * b01 + 128) >> 8) + 16);
                            dstY1[x]     = (byte)(((66 * r10 + 129 * g10 + 25 * b10 + 128) >> 8) + 16);
                            dstY1[x + 1] = (byte)(((66 * r11 + 129 * g11 + 25 * b11 + 128) >> 8) + 16);

                            int rAvg = (r00 + r01 + r10 + r11 + 2) >> 2;
                            int gAvg = (g00 + g01 + g10 + g11 + 2) >> 2;
                            int bAvg = (b00 + b01 + b10 + b11 + 2) >> 2;

                            dstUV[x]     = (byte)(((-38 * rAvg - 74 * gAvg + 112 * bAvg + 128) >> 8) + 128);
                            dstUV[x + 1] = (byte)(((112 * rAvg - 94 * gAvg - 18 * bAvg + 128) >> 8) + 128);
                        }
                    }
                }
                else
                {
                    for (int pair = pairStart; pair < pairEnd; pair++)
                    {
                        int y0 = pair << 1;
                        int y1 = y0 + 1;

                        uint* srcRow0 = (uint*)(pSrc + (long)pMapY[y0] * srcStride);
                        uint* srcRow1 = (uint*)(pSrc + (long)pMapY[y1] * srcStride);

                        byte* dstY0 = pDst + (long)y0 * dstW;
                        byte* dstY1 = pDst + (long)y1 * dstW;
                        byte* dstUV = pDst + yPlaneSize + (long)pair * dstW;

                        for (int x = 0; x < dstW; x += 2)
                        {
                            int mx0 = pMapX[x];
                            int mx1 = pMapX[x + 1];

                            uint c00 = srcRow0[mx0];
                            uint c01 = srcRow0[mx1];
                            uint c10 = srcRow1[mx0];
                            uint c11 = srcRow1[mx1];

                            int b00 = (int)(c00 & 0xFF), g00 = (int)((c00 >> 8) & 0xFF), r00 = (int)((c00 >> 16) & 0xFF);
                            int b01 = (int)(c01 & 0xFF), g01 = (int)((c01 >> 8) & 0xFF), r01 = (int)((c01 >> 16) & 0xFF);
                            int b10 = (int)(c10 & 0xFF), g10 = (int)((c10 >> 8) & 0xFF), r10 = (int)((c10 >> 16) & 0xFF);
                            int b11 = (int)(c11 & 0xFF), g11 = (int)((c11 >> 8) & 0xFF), r11 = (int)((c11 >> 16) & 0xFF);

                            dstY0[x]     = (byte)(((66 * r00 + 129 * g00 + 25 * b00 + 128) >> 8) + 16);
                            dstY0[x + 1] = (byte)(((66 * r01 + 129 * g01 + 25 * b01 + 128) >> 8) + 16);
                            dstY1[x]     = (byte)(((66 * r10 + 129 * g10 + 25 * b10 + 128) >> 8) + 16);
                            dstY1[x + 1] = (byte)(((66 * r11 + 129 * g11 + 25 * b11 + 128) >> 8) + 16);

                            int rAvg = (r00 + r01 + r10 + r11 + 2) >> 2;
                            int gAvg = (g00 + g01 + g10 + g11 + 2) >> 2;
                            int bAvg = (b00 + b01 + b10 + b11 + 2) >> 2;

                            dstUV[x]     = (byte)(((-38 * rAvg - 74 * gAvg + 112 * bAvg + 128) >> 8) + 128);
                            dstUV[x + 1] = (byte)(((112 * rAvg - 94 * gAvg - 18 * bAvg + 128) >> 8) + 128);
                        }
                    }
                }
            }
        });
    }

    public void Dispose()
    {
        _duplication?.Dispose();
        _duplication = null;
        _stagingTexture?.Dispose();
        _stagingTexture = null;
        _stagingWidth = 0;
        _stagingHeight = 0;
        _stagingFormat = Format.Unknown;
        _context?.Dispose();
        _context = null;
        _device?.Dispose();
        _device = null;
        _hasFrame = false;
    }
}
