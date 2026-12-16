using System.Runtime.InteropServices;

namespace Capture.Interop;

/// <summary>
/// The parts of libvpx that encoding and decoding VP8 take, from the vpx.dll beside the program (libvpx
/// 1.17.0, VP8 only, built for 64-bit Windows with Visual C++ by native/libvpx/build.ps1, with the
/// C runtime inside it, so it needs nothing but Windows).
/// <para>
/// The structs are laid out as libvpx 1.17's headers have them for 64-bit Windows, where a C
/// <c>long</c> is 32 bits; only the fields used are named, and the rest is kept as padding. A test
/// checks them, and the constants, against what native/libvpx/layout.c printed when the library
/// was built, so a libvpx whose layout moved fails there. The names are libvpx's, except that an
/// image's planes and strides, arrays in C, are a field each (planeY, strideY...), and so are the
/// parts of a timebase and of a buffer.
/// </para>
/// </summary>
internal static unsafe partial class Vpx
{
    /// <summary>
    /// VPX_ENCODER_ABI_VERSION of libvpx 1.17: 18 + VPX_CODEC_ABI_VERSION (9) +
    /// VPX_EXT_RATECTRL_ABI_VERSION (12). An encoder made with another is refused.
    /// </summary>
    public const int EncoderAbiVersion = 39;

    /// <summary>
    /// VPX_DECODER_ABI_VERSION of libvpx 1.17: 3 + VPX_CODEC_ABI_VERSION (9). A decoder made with
    /// another is refused.
    /// </summary>
    public const int DecoderAbiVersion = 12;

    /// <summary>VPX_IMG_FMT_I420: 8-bit Y, then U and V at half the width and height.</summary>
    public const int ImageFormatI420 = 0x102;

    /// <summary>VPX_DL_REALTIME: encode each frame as fast as the speed allows (vpx_codec_encode's deadline).</summary>
    public const uint DeadlineRealtime = 1;

    /// <summary>VPX_EFLAG_FORCE_KF: make this frame a key frame.</summary>
    public const int ForceKeyFrame = 1;

    /// <summary>VPX_FRAME_IS_KEY: a packet's frame is a key frame.</summary>
    public const uint FrameIsKey = 1;

    /// <summary>VPX_CODEC_CX_FRAME_PKT: a packet holding (part of) an encoded frame.</summary>
    public const int FramePacket = 0;

    /// <summary>VPX_CBR: rate control that keeps to the bit rate, for a live stream.</summary>
    public const int ConstantBitrate = 1;

    /// <summary>VPX_ERROR_RESILIENT_DEFAULT: a frame does not lean on what a lost frame before it would have set up.</summary>
    public const uint ErrorResilientDefault = 1;

    /// <summary>VPX_KF_AUTO: key frames at most kf_max_dist frames apart, and wherever the encoder decides.</summary>
    public const int KeyFramesAuto = 1;

    /// <summary>vpx_codec_err_t VPX_CODEC_OK.</summary>
    public const int Ok = 0;

    private const string Library = "vpx";

    /// <summary>The VP8 encoder's controls (vp8e_enc_control_id), for <see cref="vpx_codec_control_"/>.</summary>
    public enum Control
    {
        /// <summary>VP8E_SET_CPUUSED: the speed, -16 to 16; higher is faster and worse.</summary>
        CpuUsed = 13,

        /// <summary>VP8E_SET_NOISE_SENSITIVITY: 0 for no noise reduction.</summary>
        NoiseSensitivity = 15,

        /// <summary>VP8E_SET_STATIC_THRESHOLD: how little a macroblock may change and be left as it was.</summary>
        StaticThreshold = 17,

        /// <summary>VP8E_SET_TOKEN_PARTITIONS: 2^n partitions, which a decoder can decode in parallel.</summary>
        TokenPartitions = 18,

        /// <summary>VP8E_SET_MAX_INTRA_BITRATE_PCT: the largest a key frame may be, as a share (in percent) of a frame's bits at the bit rate.</summary>
        MaxIntraBitratePercent = 26,

        /// <summary>VP8E_SET_SCREEN_CONTENT_MODE: 1 for screen content.</summary>
        ScreenContentMode = 31,
    }

    /// <summary>const char *vpx_codec_version_str(void): "v1.17.0".</summary>
    [LibraryImport(Library)]
    public static partial nint vpx_codec_version_str();

    /// <summary>vpx_codec_iface_t *vpx_codec_vp8_cx(void): the VP8 encoder.</summary>
    [LibraryImport(Library)]
    public static partial nint vpx_codec_vp8_cx();

    /// <summary>vpx_codec_err_t vpx_codec_enc_config_default(vpx_codec_iface_t *iface, vpx_codec_enc_cfg_t *cfg, unsigned int usage).</summary>
    [LibraryImport(Library)]
    public static partial int vpx_codec_enc_config_default(nint iface, EncoderConfig* cfg, uint usage);

    /// <summary>vpx_codec_err_t vpx_codec_enc_init_ver(vpx_codec_ctx_t *ctx, vpx_codec_iface_t *iface, const vpx_codec_enc_cfg_t *cfg, vpx_codec_flags_t flags, int ver).</summary>
    [LibraryImport(Library)]
    public static partial int vpx_codec_enc_init_ver(CodecContext* ctx, nint iface, EncoderConfig* cfg, int flags, int ver);

    /// <summary>vpx_codec_err_t vpx_codec_enc_config_set(vpx_codec_ctx_t *ctx, const vpx_codec_enc_cfg_t *cfg): a new bit rate, say, for an encoder that runs.</summary>
    [LibraryImport(Library)]
    public static partial int vpx_codec_enc_config_set(CodecContext* ctx, EncoderConfig* cfg);

    /// <summary>
    /// vpx_codec_err_t vpx_codec_control_(vpx_codec_ctx_t *ctx, int ctrl_id, ...), with one int: in C
    /// it takes any arguments, and on 64-bit Windows an int among them is passed as in any other call.
    /// </summary>
    [LibraryImport(Library)]
    public static partial int vpx_codec_control_(CodecContext* ctx, Control id, int value);

    /// <summary>
    /// vpx_codec_err_t vpx_codec_encode(vpx_codec_ctx_t *ctx, const vpx_image_t *img, vpx_codec_pts_t pts,
    /// unsigned long duration, vpx_enc_frame_flags_t flags, unsigned long deadline).
    /// </summary>
    [LibraryImport(Library)]
    public static partial int vpx_codec_encode(CodecContext* ctx, Image* img, long pts, uint duration, int flags, uint deadline);

    /// <summary>const vpx_codec_cx_pkt_t *vpx_codec_get_cx_data(vpx_codec_ctx_t *ctx, vpx_codec_iter_t *iter): the next packet of output, or null.</summary>
    [LibraryImport(Library)]
    public static partial Packet* vpx_codec_get_cx_data(CodecContext* ctx, nint* iter);

    /// <summary>vpx_codec_err_t vpx_codec_destroy(vpx_codec_ctx_t *ctx).</summary>
    [LibraryImport(Library)]
    public static partial int vpx_codec_destroy(CodecContext* ctx);

    /// <summary>vpx_codec_iface_t *vpx_codec_vp8_dx(void): the VP8 decoder.</summary>
    [LibraryImport(Library)]
    public static partial nint vpx_codec_vp8_dx();

    /// <summary>vpx_codec_err_t vpx_codec_dec_init_ver(vpx_codec_ctx_t *ctx, vpx_codec_iface_t *iface, const vpx_codec_dec_cfg_t *cfg, vpx_codec_flags_t flags, int ver).</summary>
    [LibraryImport(Library)]
    public static partial int vpx_codec_dec_init_ver(CodecContext* ctx, nint iface, DecoderConfig* cfg, int flags, int ver);

    /// <summary>vpx_codec_err_t vpx_codec_decode(vpx_codec_ctx_t *ctx, const uint8_t *data, unsigned int data_sz, void *user_priv, long deadline): a deadline of 0 is as good as it can.</summary>
    [LibraryImport(Library)]
    public static partial int vpx_codec_decode(CodecContext* ctx, byte* data, uint size, nint userPriv, int deadline);

    /// <summary>vpx_image_t *vpx_codec_get_frame(vpx_codec_ctx_t *ctx, vpx_codec_iter_t *iter): the pictures decoded, one a call, then null.</summary>
    [LibraryImport(Library)]
    public static partial Image* vpx_codec_get_frame(CodecContext* ctx, nint* iter);

    /// <summary>const char *vpx_codec_err_to_string(vpx_codec_err_t err).</summary>
    [LibraryImport(Library)]
    public static partial nint vpx_codec_err_to_string(int err);

    /// <summary>const char *vpx_codec_error_detail(const vpx_codec_ctx_t *ctx): more about the last error, or null.</summary>
    [LibraryImport(Library)]
    public static partial nint vpx_codec_error_detail(CodecContext* ctx);

    /// <summary>The library's version, "v1.17.0"; throws (DllNotFoundException and the like) when it cannot be loaded.</summary>
    public static string Version() => Marshal.PtrToStringAnsi(vpx_codec_version_str()) ?? "unknown";

    /// <summary>Why a call failed, for people: libvpx's name for the error and, given the encoder, its detail.</summary>
    public static string Describe(int error, CodecContext* ctx = null)
    {
        string text = Marshal.PtrToStringAnsi(vpx_codec_err_to_string(error)) ?? $"error {error}";
        string? detail = ctx is null ? null : Marshal.PtrToStringAnsi(vpx_codec_error_detail(ctx));
        return string.IsNullOrEmpty(detail) ? text : $"{text}: {detail}";
    }

    /// <summary>Throws <see cref="InvalidOperationException"/> for <paramref name="operation"/> if <paramref name="error"/> is not <see cref="Ok"/>.</summary>
    public static void Check(int error, string operation, CodecContext* ctx = null)
    {
        if (error != Ok)
        {
            throw new InvalidOperationException($"{operation} failed: {Describe(error, ctx)}.");
        }
    }

    /// <summary>vpx_codec_ctx_t: an encoder; libvpx fills it in, and it stays where it is until destroyed.</summary>
    [StructLayout(LayoutKind.Sequential)]
    public struct CodecContext
    {
        public nint name;
        public nint iface;
        public int err;
        public nint err_detail;
        public int init_flags;
        public nint config;
        public nint priv;
    }

    /// <summary>vpx_codec_dec_cfg_t: how many threads may decode (VP8 uses them only for partitions), and the size, which the stream says anyway.</summary>
    [StructLayout(LayoutKind.Sequential)]
    public struct DecoderConfig
    {
        public uint threads;
        public uint w;
        public uint h;
    }

    /// <summary>vpx_codec_enc_cfg_t, 504 bytes: an encoder's settings.</summary>
    [StructLayout(LayoutKind.Sequential, Size = 504)]
    public struct EncoderConfig
    {
        public uint g_usage;
        public uint g_threads;
        public uint g_profile;
        public uint g_w;
        public uint g_h;
        public int g_bit_depth;
        public uint g_input_bit_depth;
        public int g_timebase_num;
        public int g_timebase_den;
        public uint g_error_resilient;
        public int g_pass;
        public uint g_lag_in_frames;
        public uint rc_dropframe_thresh;
        public uint rc_resize_allowed;
        public uint rc_scaled_width;
        public uint rc_scaled_height;
        public uint rc_resize_up_thresh;
        public uint rc_resize_down_thresh;
        public int rc_end_usage;
        public nint rc_twopass_stats_in_buf;
        public nuint rc_twopass_stats_in_sz;
        public nint rc_firstpass_mb_stats_in_buf;
        public nuint rc_firstpass_mb_stats_in_sz;
        public uint rc_target_bitrate;
        public uint rc_min_quantizer;
        public uint rc_max_quantizer;
        public uint rc_undershoot_pct;
        public uint rc_overshoot_pct;
        public uint rc_buf_sz;
        public uint rc_buf_initial_sz;
        public uint rc_buf_optimal_sz;
        public uint rc_2pass_vbr_bias_pct;
        public uint rc_2pass_vbr_minsection_pct;
        public uint rc_2pass_vbr_maxsection_pct;
        public uint rc_2pass_vbr_corpus_complexity;
        public int kf_mode;
        public uint kf_min_dist;
        public uint kf_max_dist;

        // ss_number_layers onwards: spatial and temporal layers, which a VP8 stream for viewers does not use.
    }

    /// <summary>vpx_image_t, 136 bytes: a picture to encode, whose planes stay the caller's.</summary>
    [StructLayout(LayoutKind.Sequential)]
    public struct Image
    {
        public int fmt;
        public int cs;
        public int range;
        public uint w;
        public uint h;
        public uint bit_depth;
        public uint d_w;
        public uint d_h;
        public uint r_w;
        public uint r_h;
        public uint x_chroma_shift;
        public uint y_chroma_shift;
        public byte* planeY;
        public byte* planeU;
        public byte* planeV;
        public byte* planeAlpha;
        public int strideY;
        public int strideU;
        public int strideV;
        public int strideAlpha;
        public int bps;
        public nint user_priv;
        public nint img_data;
        public int img_data_owner;
        public int self_allocd;
        public nint fb_priv;
    }

    /// <summary>vpx_codec_cx_pkt_t, 136 bytes, as far as a frame packet's fields go.</summary>
    [StructLayout(LayoutKind.Sequential, Size = 136)]
    public struct Packet
    {
        public int kind;
        public byte* buf;
        public nuint sz;
        public long pts;
        public uint duration;
        public uint flags;
        public int partition_id;
    }
}
