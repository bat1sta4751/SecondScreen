using System;
using System.Buffers;
using System.Collections.Generic;
using System.Runtime.InteropServices;
using SharpGen.Runtime;
using Vortice.MediaFoundation;

namespace SecondScreen.Desktop.Encoding;

public readonly struct EncodedFrame
{
    public byte[] Buffer { get; }
    public int Length { get; }
    public bool IsKeyframe { get; }
    public long TimestampUs { get; }
    public bool IsPooled { get; }

    public EncodedFrame(byte[] buffer, int length, bool isKeyframe, long timestampUs, bool isPooled)
    {
        Buffer = buffer;
        Length = length;
        IsKeyframe = isKeyframe;
        TimestampUs = timestampUs;
        IsPooled = isPooled;
    }

    public void ReturnBuffer()
    {
        if (IsPooled && Buffer.Length > 0)
        {
            ArrayPool<byte>.Shared.Return(Buffer);
        }
    }
}

/// <summary>
/// Low-latency Windows Media Foundation H.264 / HEVC Encoder MFT.
/// Prioritizes hardware encoders (NVENC, Intel QuickSync, AMD AMF) and falls back seamlessly to software H.264.
/// </summary>
public sealed class MediaFoundationEncoder : IDisposable
{
    private static readonly Guid CODECAPI_AVEncCommonRateControlMode = new("1c0608e9-370c-4710-8a58-cb6181c42423");
    private static readonly Guid CODECAPI_AVEncCommonMeanBitRate = new("f7222374-2144-4815-b550-a37f8e12ee52");
    private static readonly Guid CODECAPI_AVEncCommonQuality = new("fcbf57a3-7ea5-4b0c-9644-69b40c39c391");
    private static readonly Guid CODECAPI_AVLowLatencyMode = new("9c27891a-ed7a-40e1-88e8-b22727a024ee");
    private static readonly Guid CODECAPI_AVEncMPVGOPSize = new("95f31b26-95a4-41aa-9303-246a7fc6eef1");
    private static readonly Guid CODECAPI_AVEncVideoForceKeyFrame = new("398c1b98-8353-475a-9ef2-8f265d260345");
    private static readonly Guid MF_TRANSFORM_ASYNC = new("f81a699a-649a-497d-8c73-29f8fed6ad7a");
    private static readonly Guid MF_TRANSFORM_ASYNC_UNLOCK = new("e5666d6b-3422-4eb6-a421-da7db1f8e207");
    private static readonly Guid MFT_FRIENDLY_NAME_Attribute = new("314ffbae-5b41-4c95-9c19-4e7d586face3");

    private static bool _mfStarted;
    private static readonly object MfLock = new();

    private IMFTransform? _mft;
    private IMFMediaEventGenerator? _eventGen;
    private ICodecAPI? _codecApi;
    private bool _isAsync;
    private int _width;
    private int _height;
    private int _fps;
    private bool _isHevc;
    private int _outputBufferSize;
    private bool _mftProvidesSamples;
    private long _frameCounter;
    private int _needInputCount;

    public string EncoderName { get; private set; } = "Uninitialized";
    public string ActiveCodec => _isHevc ? "hevc" : "h264";
    public bool IsHardware { get; private set; }

    public bool Initialize(int width, int height, int fps, int bitrateMbps, string requestedCodec)
    {
        Dispose();
        EnsureMfStarted();

        _width = width;
        _height = height;
        _fps = fps;
        _frameCounter = 0;
        _needInputCount = 0;

        bool wantHevc = requestedCodec.Equals("hevc", StringComparison.OrdinalIgnoreCase);

        // Try requested codec hardware -> requested codec software (for H.264) -> H.264 hardware -> H.264 software
        var attempts = new List<(Guid Subtype, bool Hevc, bool Hardware)>();
        if (wantHevc)
        {
            attempts.Add((VideoFormatGuids.Hevc, true, true));
            attempts.Add((VideoFormatGuids.H264, false, true));
            attempts.Add((VideoFormatGuids.H264, false, false));
        }
        else
        {
            attempts.Add((VideoFormatGuids.H264, false, true));
            attempts.Add((VideoFormatGuids.H264, false, false));
        }

        foreach (var (subtype, isHevc, hardware) in attempts)
        {
            if (TryCreateAndConfigureMft(subtype, isHevc, hardware, bitrateMbps))
                return true;
        }

        return false;
    }

    private bool TryCreateAndConfigureMft(Guid outputSubtype, bool isHevc, bool hardware, int bitrateMbps)
    {
        var outputTypeInfo = new RegisterTypeInfo
        {
            GuidMajorType = MediaTypeGuids.Video,
            GuidSubtype = outputSubtype
        };

        var flags = hardware
            ? (EnumFlag.EnumFlagHardware | EnumFlag.EnumFlagAsyncmft | EnumFlag.EnumFlagSortandfilter)
            : (EnumFlag.EnumFlagSyncmft | EnumFlag.EnumFlagSortandfilter);

        var activates = new List<IMFActivate>();
        IntPtr ppActivate = IntPtr.Zero;
        try
        {
            MediaFactory.MFTEnumEx(
                TransformCategoryGuids.VideoEncoder,
                (uint)flags,
                null,
                outputTypeInfo,
                out ppActivate,
                out uint count);

            if (ppActivate != IntPtr.Zero && count > 0)
            {
                for (int i = 0; i < (int)count; i++)
                {
                    IntPtr pAct = Marshal.ReadIntPtr(ppActivate, i * IntPtr.Size);
                    if (pAct != IntPtr.Zero)
                        activates.Add(new IMFActivate(pAct));
                }
            }
        }
        catch
        {
            return false;
        }
        finally
        {
            if (ppActivate != IntPtr.Zero)
                Marshal.FreeCoTaskMem(ppActivate);
        }

        if (activates.Count == 0)
            return false;

        try
        {
            foreach (var activate in activates)
            {
                string friendlyName = hardware ? "Hardware Encoder" : "Software H.264";
                try
                {
                    friendlyName = activate.GetString(MFT_FRIENDLY_NAME_Attribute);
                }
                catch { }

                IMFTransform? mft = null;
                try
                {
                    mft = activate.ActivateObject<IMFTransform>();
                    if (ConfigureMft(mft, outputSubtype, isHevc, hardware, bitrateMbps, friendlyName))
                    {
                        _mft = mft;
                        _isHevc = isHevc;
                        IsHardware = hardware;
                        EncoderName = friendlyName;
                        return true;
                    }
                    mft.Dispose();
                }
                catch
                {
                    mft?.Dispose();
                }
            }
        }
        finally
        {
            foreach (var act in activates)
                act.Dispose();
        }

        return false;
    }

    private bool ConfigureMft(IMFTransform mft, Guid outputSubtype, bool isHevc, bool hardware, int bitrateMbps, string friendlyName)
    {
        _isAsync = false;
        _eventGen = null;
        _codecApi = null;

        // Check & unlock async MFT if required (common for NVENC / QSV / AMF hardware encoders)
        try
        {
            using var attrs = mft.Attributes;
            if (attrs != null)
            {
                uint asyncVal = 0;
                try { asyncVal = attrs.GetUInt32(MF_TRANSFORM_ASYNC); } catch { }
                if (asyncVal != 0)
                {
                    attrs.Set(MF_TRANSFORM_ASYNC_UNLOCK, 1u);
                    _isAsync = true;
                    _eventGen = mft.QueryInterface<IMFMediaEventGenerator>();
                }
            }
        }
        catch
        {
            if (hardware) return false;
        }

        // Configure ICodecAPI low-latency settings before setting types (some MFTs prefer before, some after; we try both)
        try
        {
            _codecApi = Marshal.GetObjectForIUnknown(mft.NativePointer) as ICodecAPI;
        }
        catch { }

        ApplyCodecApiSettings(bitrateMbps);

        // Configure output media type
        using var outType = MediaFactory.MFCreateMediaType();
        outType.Set(MediaTypeAttributeKeys.MajorType, MediaTypeGuids.Video);
        outType.Set(MediaTypeAttributeKeys.Subtype, outputSubtype);
        outType.Set(MediaTypeAttributeKeys.AvgBitrate, (uint)(bitrateMbps * 1_000_000));
        outType.Set(MediaTypeAttributeKeys.InterlaceMode, (uint)VideoInterlaceMode.Progressive);
        outType.Set(MediaTypeAttributeKeys.FrameSize, PackUInt64((uint)_width, (uint)_height));
        outType.Set(MediaTypeAttributeKeys.FrameRate, PackUInt64((uint)_fps, 1));
        if (!isHevc)
        {
            // H.264 Main Profile (77) for universal Android hardware decoding + crisp text
            outType.Set(MediaTypeAttributeKeys.Mpeg2Profile, 77u);
        }

        mft.SetOutputType(0, outType, 0);

        // Configure input media type (NV12)
        using var inType = MediaFactory.MFCreateMediaType();
        inType.Set(MediaTypeAttributeKeys.MajorType, MediaTypeGuids.Video);
        inType.Set(MediaTypeAttributeKeys.Subtype, VideoFormatGuids.NV12);
        inType.Set(MediaTypeAttributeKeys.InterlaceMode, (uint)VideoInterlaceMode.Progressive);
        inType.Set(MediaTypeAttributeKeys.FrameSize, PackUInt64((uint)_width, (uint)_height));
        inType.Set(MediaTypeAttributeKeys.FrameRate, PackUInt64((uint)_fps, 1));

        mft.SetInputType(0, inType, 0);

        // Re-apply low latency / bitrate / GOP settings after types are locked in
        ApplyCodecApiSettings(bitrateMbps);

        var outStreamInfo = mft.GetOutputStreamInfo(0);
        _mftProvidesSamples = (outStreamInfo.Flags & (int)(OutputStreamInfoFlags.OutputStreamProvidesSamples | OutputStreamInfoFlags.OutputStreamCanProvideSamples)) != 0;
        _outputBufferSize = Math.Max((int)outStreamInfo.Size, _width * _height);

        mft.ProcessMessage(TMessageType.MessageNotifyBeginStreaming, UIntPtr.Zero);
        mft.ProcessMessage(TMessageType.MessageNotifyStartOfStream, UIntPtr.Zero);

        return true;
    }

    private void ApplyCodecApiSettings(int bitrateMbps)
    {
        if (_codecApi == null) return;
        try
        {
            object lowLatency = true;
            _codecApi.SetValue(CODECAPI_AVLowLatencyMode, ref lowLatency);
        }
        catch { }

        try
        {
            // 3 = eAVEncCommonRateControlMode_LowDelayVBR, 0 = CBR
            object rcMode = (uint)3;
            if (_codecApi.SetValue(CODECAPI_AVEncCommonRateControlMode, ref rcMode) != 0)
            {
                object cbr = (uint)0;
                _codecApi.SetValue(CODECAPI_AVEncCommonRateControlMode, ref cbr);
            }
        }
        catch { }

        try
        {
            object bitrate = (uint)(bitrateMbps * 1_000_000);
            _codecApi.SetValue(CODECAPI_AVEncCommonMeanBitRate, ref bitrate);
        }
        catch { }

        try
        {
            // Keyframe every 2 seconds
            object gop = (uint)Math.Max(30, _fps * 2);
            _codecApi.SetValue(CODECAPI_AVEncMPVGOPSize, ref gop);
        }
        catch { }
    }

    public void RequestKeyframe()
    {
        if (_codecApi == null) return;
        try
        {
            object force = (uint)1;
            _codecApi.SetValue(CODECAPI_AVEncVideoForceKeyFrame, ref force);
        }
        catch { }
    }

    public void EncodeNv12(byte[] nv12Data, long timestampUs, bool forceKeyframe, List<EncodedFrame> outputFrames)
    {
        outputFrames.Clear();
        if (_mft == null) return;

        if (forceKeyframe)
            RequestKeyframe();

        if (_isAsync && _eventGen != null)
        {
            // Drain pending events until we have at least one NeedInput token
            int guard = 0;
            while (_needInputCount == 0 && guard++ < 16)
            {
                if (!PumpSingleAsyncEvent(outputFrames, timestampUs))
                    break;
            }
        }

        // Create input sample
        using var sample = MediaFactory.MFCreateSample();
        using var buffer = MediaFactory.MFCreateMemoryBuffer(nv12Data.Length);

        buffer.Lock(out IntPtr ptr, out _, out _);
        try
        {
            Marshal.Copy(nv12Data, 0, ptr, nv12Data.Length);
        }
        finally
        {
            buffer.Unlock();
        }
        buffer.CurrentLength = nv12Data.Length;
        sample.AddBuffer(buffer);

        long sampleDurationHns = 10_000_000L / Math.Max(1, _fps);
        long sampleTimeHns = _frameCounter++ * sampleDurationHns;
        sample.SampleTime = sampleTimeHns;
        sample.SampleDuration = sampleDurationHns;

        try
        {
            _mft.ProcessInput(0, sample, 0);
        }
        catch
        {
            return;
        }

        if (_isAsync)
            _needInputCount = Math.Max(0, _needInputCount - 1);

        if (_isAsync && _eventGen != null)
        {
            // Wait for HaveOutput (and collect any NeedInput for next frame)
            int guard = 0;
            while (outputFrames.Count == 0 && guard++ < 8)
            {
                if (!PumpSingleAsyncEvent(outputFrames, timestampUs))
                    break;
            }
        }
        else
        {
            DrainSyncOutputs(outputFrames, timestampUs);
        }
    }

    private bool PumpSingleAsyncEvent(List<EncodedFrame> outputFrames, long timestampUs)
    {
        if (_eventGen == null) return false;
        try
        {
            using var ev = _eventGen.GetEvent(0);
            var evType = ev.EventType;
            if (evType == MediaEventTypes.TransformNeedInput)
            {
                _needInputCount++;
                return true;
            }
            if (evType == MediaEventTypes.TransformHaveOutput)
            {
                ReadSingleOutput(outputFrames, timestampUs);
                return true;
            }
            return true;
        }
        catch
        {
            return false;
        }
    }

    private void DrainSyncOutputs(List<EncodedFrame> outputFrames, long timestampUs)
    {
        for (int i = 0; i < 8; i++)
        {
            if (!ReadSingleOutput(outputFrames, timestampUs))
                break;
        }
    }

    private bool ReadSingleOutput(List<EncodedFrame> outputFrames, long timestampUs)
    {
        if (_mft == null) return false;

        IMFSample? allocatedSample = null;
        IMFMediaBuffer? allocatedBuffer = null;

        try
        {
            var dataBuffer = new OutputDataBuffer { StreamID = 0 };

            if (!_mftProvidesSamples)
            {
                allocatedSample = MediaFactory.MFCreateSample();
                allocatedBuffer = MediaFactory.MFCreateMemoryBuffer(_outputBufferSize);
                allocatedSample.AddBuffer(allocatedBuffer);
                dataBuffer.Sample = allocatedSample;
            }

            var res = _mft.ProcessOutput(ProcessOutputFlags.None, 1, ref dataBuffer, out _);

            if (res == Vortice.MediaFoundation.ResultCode.TransformStreamChange)
            {
                // Re-negotiate output type if MFT signals stream change
                using var newType = _mft.GetOutputAvailableType(0, 0);
                _mft.SetOutputType(0, newType, 0);
                var info = _mft.GetOutputStreamInfo(0);
                _outputBufferSize = Math.Max((int)info.Size, _width * _height);
                return true;
            }

            if (res == Vortice.MediaFoundation.ResultCode.TransformNeedMoreInput || res.Failure)
                return false;

            var outSample = dataBuffer.Sample;
            if (outSample == null) return false;

            try
            {
                using var contig = outSample.ConvertToContiguousBuffer();
                contig.Lock(out IntPtr ptr, out _, out int currentLen);
                try
                {
                    if (currentLen > 0)
                    {
                        var pooled = ArrayPool<byte>.Shared.Rent(currentLen);
                        Marshal.Copy(ptr, pooled, 0, currentLen);
                        bool isKey = DetectKeyframe(pooled.AsSpan(0, currentLen), _isHevc);
                        outputFrames.Add(new EncodedFrame(pooled, currentLen, isKey, timestampUs, isPooled: true));
                    }
                }
                finally
                {
                    contig.Unlock();
                }
            }
            finally
            {
                if (_mftProvidesSamples)
                    outSample.Dispose();
            }

            return true;
        }
        finally
        {
            allocatedBuffer?.Dispose();
            allocatedSample?.Dispose();
        }
    }

    private static bool DetectKeyframe(ReadOnlySpan<byte> data, bool isHevc)
    {
        // Scan Annex-B start codes (00 00 01 or 00 00 00 01) and stop early at the first VCL slice NAL
        for (int i = 0; i < data.Length - 4; i++)
        {
            if (data[i] == 0 && data[i + 1] == 0)
            {
                int nalIdx = -1;
                if (data[i + 2] == 1)
                    nalIdx = i + 3;
                else if (data[i + 2] == 0 && i + 4 < data.Length && data[i + 3] == 1)
                    nalIdx = i + 4;

                if (nalIdx > 0 && nalIdx < data.Length)
                {
                    if (!isHevc)
                    {
                        int nalType = data[nalIdx] & 0x1F;
                        if (nalType == 5 || nalType == 7) // IDR or SPS
                            return true;
                        if (nalType is >= 1 and <= 4) // Non-IDR VCL slice — no need to scan compressed slice body
                            return false;
                    }
                    else
                    {
                        int nalType = (data[nalIdx] >> 1) & 0x3F;
                        if (nalType is 19 or 20 or 21 or 32 or 33) // IDR_W_RADL, IDR_N_LP, CRA, VPS, SPS
                            return true;
                        if (nalType is >= 0 and <= 9) // Non-IRAP VCL slice
                            return false;
                    }
                    i = nalIdx;
                }
            }
        }
        return false;
    }

    private static ulong PackUInt64(uint high, uint low) => ((ulong)high << 32) | low;

    private static void EnsureMfStarted()
    {
        lock (MfLock)
        {
            if (!_mfStarted)
            {
                MediaFactory.MFStartup(true);
                _mfStarted = true;
            }
        }
    }

    public void Dispose()
    {
        if (_mft != null)
        {
            try
            {
                _mft.ProcessMessage(TMessageType.MessageNotifyEndOfStream, UIntPtr.Zero);
                _mft.ProcessMessage(TMessageType.MessageCommandFlush, UIntPtr.Zero);
            }
            catch { }
        }
        if (_codecApi != null)
        {
            try { Marshal.ReleaseComObject(_codecApi); } catch { }
            _codecApi = null;
        }
        _eventGen?.Dispose();
        _eventGen = null;
        _mft?.Dispose();
        _mft = null;
    }

    [ComImport]
    [Guid("901db4c7-31ce-41a2-85dc-8fa0bf41b8da")]
    [InterfaceType(ComInterfaceType.InterfaceIsIUnknown)]
    private interface ICodecAPI
    {
        [PreserveSig] int IsSupported([In, MarshalAs(UnmanagedType.LPStruct)] Guid api);
        [PreserveSig] int IsModifiable([In, MarshalAs(UnmanagedType.LPStruct)] Guid api);
        [PreserveSig] int GetParameterRange([In, MarshalAs(UnmanagedType.LPStruct)] Guid api, out object valueMin, out object valueMax, out object steppingDelta);
        [PreserveSig] int GetParameterValues([In, MarshalAs(UnmanagedType.LPStruct)] Guid api, out IntPtr values, out uint valuesCount);
        [PreserveSig] int GetDefaultValue([In, MarshalAs(UnmanagedType.LPStruct)] Guid api, out object value);
        [PreserveSig] int GetValue([In, MarshalAs(UnmanagedType.LPStruct)] Guid api, out object value);
        [PreserveSig] int SetValue([In, MarshalAs(UnmanagedType.LPStruct)] Guid api, [In] ref object value);
        [PreserveSig] int RegisterForEvent([In, MarshalAs(UnmanagedType.LPStruct)] Guid api, IntPtr userData);
        [PreserveSig] int UnregisterForEvent([In, MarshalAs(UnmanagedType.LPStruct)] Guid api);
        [PreserveSig] int SetAllDefaults();
        [PreserveSig] int SetValueWithNotify([In, MarshalAs(UnmanagedType.LPStruct)] Guid api, [In] ref object value, out IntPtr changedParam, out uint changedParamCount);
        [PreserveSig] int SetAllDefaultsWithNotify(out IntPtr changedParam, out uint changedParamCount);
        [PreserveSig] int GetAllSettings(IntPtr stream);
        [PreserveSig] int SetAllSettings(IntPtr stream);
        [PreserveSig] int SetAllSettingsWithNotify(IntPtr stream, out IntPtr changedParam, out uint changedParamCount);
    }
}
