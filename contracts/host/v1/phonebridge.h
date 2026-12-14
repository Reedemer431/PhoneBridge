#ifndef PHONEBRIDGE_HOST_V1_H
#define PHONEBRIDGE_HOST_V1_H

#include <stddef.h>
#include <stdint.h>

#if defined(_WIN32)
#define PB_CALL __cdecl
#else
#define PB_CALL
#endif

#ifdef __cplusplus
extern "C" {
#endif

#define PB_ABI_V1 0x00010000u
typedef uintptr_t pb_session_v1;
typedef int32_t pb_status_v1;

enum pb_status_code_v1 {
    PB_OK = 0,
    PB_INVALID_ARGUMENT = -1,
    PB_PLATFORM_ERROR = -2,
    PB_CLIPBOARD_BUSY = -3,
    PB_INVALID_HANDLE = -4,
    PB_CLOSING = -5,
    PB_INVALID_FRAME = -6,
    PB_UNSUPPORTED_VERSION = -7,
    PB_SESSION_MISMATCH = -8,
    PB_UNAUTHENTICATED = -9,
    PB_QUEUE_FULL = -10,
    PB_OFFLINE = -11,
    PB_UNSUPPORTED_FEATURE = -12
};

enum pb_link_v1 { PB_LAN = 1, PB_RFCOMM = 2 };
enum pb_event_v1 { PB_SEND_FRAME = 1, PB_FIRST_NOTIFICATION = 2, PB_ACKED = 3,
    PB_TRANSFER_CONTROL = 4, PB_TRANSFER_BLOCK = 5, PB_DIRECT_CONTROL = 6 };

enum pb_transfer_support_v1 { PB_TRANSFER_LAN = 1, PB_TRANSFER_RFCOMM = 2 };

typedef void (PB_CALL *pb_event_fn_v1)(void *user, uint32_t kind,
    uint32_t link, int64_t path_id, const uint8_t *bytes, size_t length);

uint32_t PB_CALL pb_abi_version_v1(void);
pb_status_v1 PB_CALL pb_session_create_v1(const uint8_t *binding_id, size_t length,
    pb_session_v1 *out_handle);
pb_status_v1 PB_CALL pb_session_create_transfer_v1(const uint8_t *binding_id, size_t length,
    uint32_t support, pb_session_v1 *out_handle);
pb_status_v1 PB_CALL pb_session_queue_transfer_frame_v1(pb_session_v1 handle, uint32_t link,
    int64_t path_id, const uint8_t *frame, size_t length);
/* Optional wire 1.2 exports. Existing constructors retain their capabilities. */
pb_status_v1 PB_CALL pb_session_create_direct_v1(const uint8_t *binding_id, size_t length,
    uint32_t transfer_support, pb_session_v1 *out_handle);
pb_status_v1 PB_CALL pb_session_queue_direct_frame_v1(pb_session_v1 handle, int64_t rfcomm_path_id,
    const uint8_t *frame, size_t length);
pb_status_v1 PB_CALL pb_session_register_v1(pb_session_v1 handle, pb_event_fn_v1 callback, void *user);
pb_status_v1 PB_CALL pb_session_authenticated_v1(pb_session_v1 handle, uint32_t link, int64_t path_id);
pb_status_v1 PB_CALL pb_session_receive_v1(pb_session_v1 handle, uint32_t link, int64_t path_id,
    const uint8_t *frame, size_t length);
pb_status_v1 PB_CALL pb_session_disconnect_v1(pb_session_v1 handle, uint32_t link, int64_t path_id);
pb_status_v1 PB_CALL pb_session_unregister_v1(pb_session_v1 handle);
pb_status_v1 PB_CALL pb_session_destroy_v1(pb_session_v1 handle);

/* Existing Windows probe and HWND helpers. HWND belongs to WPF. */
uint64_t PB_CALL pb_platform_probe_v1(void);
int32_t PB_CALL pb_card_prepare_v1(void *hwnd);
int32_t PB_CALL pb_card_show_v1(void *hwnd);
int32_t PB_CALL pb_card_move_v1(void *hwnd, int32_t x, int32_t y, int32_t width, int32_t height);
void *PB_CALL pb_card_foreground_v1(void);
int32_t PB_CALL pb_card_copy_otp_v1(void *hwnd, const uint16_t *digits, size_t units);

#ifdef __cplusplus
}
#endif
#endif
