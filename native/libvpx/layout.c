/*
 * Prints what src/Capture/Interop/Vpx.cs declares of libvpx, as the headers of the libvpx built
 * here have it, compiled as the library was (Visual C++, 64-bit): the sizes and field offsets of
 * the structs, the ABI version and the constants. build.ps1 writes it to x64/layout.txt, and
 * Vp8EncoderTests checks Vpx.cs against that file, so a libvpx whose layout moved fails there
 * first. One line each: "size <struct> <bytes>", "offset <struct> <field> <bytes>" or
 * "value <name> <number>".
 */
#include <stddef.h>
#include <stdio.h>

#include "vpx/vp8cx.h"
#include "vpx/vpx_encoder.h"
#include "vpx/vpx_image.h"

#define SIZE(type) printf("size %s %u\n", #type, (unsigned)sizeof(type))
#define OFFSET(type, field) printf("offset %s %s %u\n", #type, #field, (unsigned)offsetof(type, field))
#define VALUE(name) printf("value %s %d\n", #name, (int)(name))

int main(void) {
  SIZE(vpx_codec_ctx_t);
  OFFSET(vpx_codec_ctx_t, name);
  OFFSET(vpx_codec_ctx_t, iface);
  OFFSET(vpx_codec_ctx_t, err);
  OFFSET(vpx_codec_ctx_t, err_detail);
  OFFSET(vpx_codec_ctx_t, init_flags);
  OFFSET(vpx_codec_ctx_t, config);
  OFFSET(vpx_codec_ctx_t, priv);

  SIZE(vpx_codec_enc_cfg_t);
  OFFSET(vpx_codec_enc_cfg_t, g_usage);
  OFFSET(vpx_codec_enc_cfg_t, g_threads);
  OFFSET(vpx_codec_enc_cfg_t, g_profile);
  OFFSET(vpx_codec_enc_cfg_t, g_w);
  OFFSET(vpx_codec_enc_cfg_t, g_h);
  OFFSET(vpx_codec_enc_cfg_t, g_bit_depth);
  OFFSET(vpx_codec_enc_cfg_t, g_input_bit_depth);
  OFFSET(vpx_codec_enc_cfg_t, g_timebase);
  OFFSET(vpx_codec_enc_cfg_t, g_error_resilient);
  OFFSET(vpx_codec_enc_cfg_t, g_pass);
  OFFSET(vpx_codec_enc_cfg_t, g_lag_in_frames);
  OFFSET(vpx_codec_enc_cfg_t, rc_dropframe_thresh);
  OFFSET(vpx_codec_enc_cfg_t, rc_resize_allowed);
  OFFSET(vpx_codec_enc_cfg_t, rc_scaled_width);
  OFFSET(vpx_codec_enc_cfg_t, rc_scaled_height);
  OFFSET(vpx_codec_enc_cfg_t, rc_resize_up_thresh);
  OFFSET(vpx_codec_enc_cfg_t, rc_resize_down_thresh);
  OFFSET(vpx_codec_enc_cfg_t, rc_end_usage);
  OFFSET(vpx_codec_enc_cfg_t, rc_twopass_stats_in);
  OFFSET(vpx_codec_enc_cfg_t, rc_firstpass_mb_stats_in);
  OFFSET(vpx_codec_enc_cfg_t, rc_target_bitrate);
  OFFSET(vpx_codec_enc_cfg_t, rc_min_quantizer);
  OFFSET(vpx_codec_enc_cfg_t, rc_max_quantizer);
  OFFSET(vpx_codec_enc_cfg_t, rc_undershoot_pct);
  OFFSET(vpx_codec_enc_cfg_t, rc_overshoot_pct);
  OFFSET(vpx_codec_enc_cfg_t, rc_buf_sz);
  OFFSET(vpx_codec_enc_cfg_t, rc_buf_initial_sz);
  OFFSET(vpx_codec_enc_cfg_t, rc_buf_optimal_sz);
  OFFSET(vpx_codec_enc_cfg_t, rc_2pass_vbr_bias_pct);
  OFFSET(vpx_codec_enc_cfg_t, rc_2pass_vbr_minsection_pct);
  OFFSET(vpx_codec_enc_cfg_t, rc_2pass_vbr_maxsection_pct);
  OFFSET(vpx_codec_enc_cfg_t, rc_2pass_vbr_corpus_complexity);
  OFFSET(vpx_codec_enc_cfg_t, kf_mode);
  OFFSET(vpx_codec_enc_cfg_t, kf_min_dist);
  OFFSET(vpx_codec_enc_cfg_t, kf_max_dist);

  SIZE(vpx_image_t);
  OFFSET(vpx_image_t, fmt);
  OFFSET(vpx_image_t, cs);
  OFFSET(vpx_image_t, range);
  OFFSET(vpx_image_t, w);
  OFFSET(vpx_image_t, h);
  OFFSET(vpx_image_t, bit_depth);
  OFFSET(vpx_image_t, d_w);
  OFFSET(vpx_image_t, d_h);
  OFFSET(vpx_image_t, r_w);
  OFFSET(vpx_image_t, r_h);
  OFFSET(vpx_image_t, x_chroma_shift);
  OFFSET(vpx_image_t, y_chroma_shift);
  OFFSET(vpx_image_t, planes);
  OFFSET(vpx_image_t, stride);
  OFFSET(vpx_image_t, bps);
  OFFSET(vpx_image_t, user_priv);
  OFFSET(vpx_image_t, img_data);
  OFFSET(vpx_image_t, img_data_owner);
  OFFSET(vpx_image_t, self_allocd);
  OFFSET(vpx_image_t, fb_priv);

  SIZE(vpx_codec_cx_pkt_t);
  OFFSET(vpx_codec_cx_pkt_t, kind);
  OFFSET(vpx_codec_cx_pkt_t, data.frame.buf);
  OFFSET(vpx_codec_cx_pkt_t, data.frame.sz);
  OFFSET(vpx_codec_cx_pkt_t, data.frame.pts);
  OFFSET(vpx_codec_cx_pkt_t, data.frame.duration);
  OFFSET(vpx_codec_cx_pkt_t, data.frame.flags);
  OFFSET(vpx_codec_cx_pkt_t, data.frame.partition_id);

  VALUE(VPX_ENCODER_ABI_VERSION);
  VALUE(VPX_IMG_FMT_I420);
  VALUE(VPX_DL_REALTIME);
  VALUE(VPX_EFLAG_FORCE_KF);
  VALUE(VPX_FRAME_IS_KEY);
  VALUE(VPX_CODEC_CX_FRAME_PKT);
  VALUE(VPX_CBR);
  VALUE(VPX_ERROR_RESILIENT_DEFAULT);
  VALUE(VPX_KF_AUTO);
  VALUE(VPX_CODEC_OK);
  VALUE(VP8E_SET_CPUUSED);
  VALUE(VP8E_SET_NOISE_SENSITIVITY);
  VALUE(VP8E_SET_STATIC_THRESHOLD);
  VALUE(VP8E_SET_TOKEN_PARTITIONS);
  VALUE(VP8E_SET_MAX_INTRA_BITRATE_PCT);
  VALUE(VP8E_SET_SCREEN_CONTENT_MODE);
  return 0;
}
