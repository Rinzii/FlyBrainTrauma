#ifndef FBT_H
#define FBT_H

#include <stdint.h>

#if defined(_WIN32)
    #if defined(FBT_BUILDING_LIBRARY)
        #define FBT_API __declspec(dllexport)
    #else
        #define FBT_API __declspec(dllimport)
    #endif
#else
    #define FBT_API __attribute__((visibility("default")))
#endif

#ifdef __cplusplus
    #define FBT_NOEXCEPT noexcept
extern "C" {
#else
    #define FBT_NOEXCEPT
#endif

#define FBT_ABI_VERSION 1u
#define FBT_MEMORY_VERSION 1u
#define FBT_MAX_STEPS_PER_FRAME 400u
#define FBT_STEPS_PER_WINDOW 4u

/* Calls on the same engine must not overlap. Submitted frames run asynchronously. */
typedef struct fbt_engine fbt_engine;
typedef struct fbt_snapshot fbt_snapshot;
typedef uint32_t fbt_status;

enum
{
    FBT_OK               = 0,
    FBT_BAD_ARGUMENT     = 1,
    FBT_BAD_HANDLE       = 2,
    FBT_CAPACITY         = 3,
    FBT_WRONG_STATE      = 4,
    FBT_VERSION_MISMATCH = 5,
    FBT_INTERNAL         = 6,
    FBT_UNSUPPORTED      = 7,
};

enum
{
    FBT_BACKEND_SCALAR = 1,
    FBT_BACKEND_HIP    = 2,
    FBT_BACKEND_AUTO   = 3,
    FBT_BACKEND_METAL  = 4,
    FBT_BACKEND_CUDA   = 5,
};

enum
{
    FBT_DEVICE_READY      = 0,
    FBT_DEVICE_NOT_BUILT  = 1,
    FBT_DEVICE_NO_RUNTIME = 2,
    FBT_DEVICE_NO_TARGET  = 3,
    FBT_DEVICE_MODULE     = 4,
    FBT_DEVICE_MEMORY     = 5,
    FBT_DEVICE_GRAPH      = 6,
    FBT_DEVICE_FAULT      = 7,
    FBT_DEVICE_HEADROOM   = 8,
};

enum
{
    FBT_TYPE_OBSERVATION   = 1,
    FBT_TYPE_COMMAND       = 2,
    FBT_TYPE_FRAME_HEADER  = 3,
    FBT_TYPE_ENGINE_CONFIG = 4,
    FBT_TYPE_BRAIN_CONFIG  = 5,
    FBT_TYPE_STATS         = 6,
    FBT_TYPE_POLL_STATUS   = 7,
};

enum
{
    FBT_OBSERVATION_LOOMING = 1,
    FBT_OBSERVATION_CREW    = 2,
    FBT_OBSERVATION_CONTACT = 3,
};

enum
{
    FBT_LOOMING_SIZE_DEG            = 0,
    FBT_LOOMING_EXPANSION_DEG_PER_S = 1,
    FBT_LOOMING_BEARING_DEG         = 2,
    FBT_LOOMING_CONTRAST            = 3,
    FBT_CREW_LEFT_STRENGTH          = 4,
    FBT_CREW_RIGHT_STRENGTH         = 5,
};

enum
{
    FBT_COMMAND_SWIM = 1,
};

enum
{
    FBT_COMMAND_FLAG_MUTED        = 1u,
    FBT_COMMAND_FLAG_SILENT_INPUT = 2u,
    FBT_COMMAND_FLAG_OVERLOAD     = 4u,
    FBT_COMMAND_FLAG_RESTING      = 8u,
    FBT_COMMAND_FLAG_RECOVERING   = 16u,
    FBT_COMMAND_FLAG_DISCHARGED   = 32u,
};

typedef struct fbt_engine_config
{
    uint32_t abi_version;
    uint32_t backend;
    uint32_t frame_capacity;
    uint32_t records_per_frame;
    uint32_t command_capacity;
} fbt_engine_config;

typedef struct fbt_brain_config
{
    uint64_t brain_id;
    uint64_t body_handle;
    uint64_t seed;
    uint32_t binding_version;
    uint32_t reserved;
} fbt_brain_config;

typedef struct fbt_frame_header
{
    uint64_t update_index;
    uint32_t round_epoch;
    uint32_t steps_owed;
} fbt_frame_header;

typedef struct fbt_observation
{
    uint64_t brain_id;
    uint64_t body_handle;
    uint32_t binding_version;
    uint16_t slot;
    uint16_t kind;
    float values[6];
} fbt_observation;

typedef struct fbt_command
{
    uint64_t brain_id;
    uint64_t body_handle;
    uint64_t neural_step;
    uint64_t sequence;
    uint64_t update_index;
    uint32_t round_epoch;
    uint32_t binding_version;
    uint16_t slot;
    uint16_t kind;
    uint32_t flags;
    /* Thrust runs from 0 to 1. */
    float thrust;
    /* Turn ranges from -1 (left) to 1 (right). */
    float turn;
    float lc4_hz[2];
    float lplc2_hz[2];
    uint32_t giant_fiber_spikes;
    uint32_t turn_spikes[2];
    uint32_t slice_spikes;
    uint32_t slice_steps;
    float slice_wall_ms;
    float approach;
    float act_hz;
} fbt_command;

typedef struct fbt_poll_status
{
    uint64_t newest_update_index;
    uint64_t lag_steps;
    uint64_t frames_refused;
    /* Frames submitted and not yet finished. The one running counts. */
    uint32_t queued_frames;
    uint32_t reserved;
} fbt_poll_status;

typedef struct fbt_stats
{
    uint64_t frames_submitted;
    uint64_t frames_refused;
    uint64_t slices_completed;
    uint64_t commands_published;
    uint64_t commands_dropped;
    uint64_t records_rejected;
    uint64_t steps_completed;
    uint64_t steps_owed;
    uint64_t graph_checksum;
    uint64_t motor_map_hash;
    double slice_wall_ms_total;
    double slice_wall_ms_max;
} fbt_stats;

typedef struct fbt_device
{
    uint32_t requested;
    uint32_t backend;
    uint32_t fallback;
    uint32_t threads;
    uint32_t batch;
    uint32_t queued;
    uint64_t allocated_bytes;
    uint64_t total_bytes;
    uint64_t free_bytes;
    uint64_t dispatches;
    float kernel_ms;
    float upload_ms;
    float download_ms;
    float sync_ms;
    float busy;
    float prepare_ms;
    float finish_ms;
    float worker_ms;
    char name[128];
} fbt_device;

typedef struct fbt_schedule
{
    uint64_t applied;
    uint64_t rejected;
    uint64_t migrations;
    uint32_t workers;
    uint32_t gpu_limit;
    uint32_t cpu_brains;
    uint32_t gpu_brains;
    float cpu_ms;
    float gpu_ms;
    float overlap_ms;
    uint32_t reserve;
} fbt_schedule;

typedef struct fbt_experience
{
    uint32_t left;
    uint32_t right;
    uint32_t reward;
    uint32_t punishment;
    uint32_t freeze;
} fbt_experience;

typedef struct fbt_memory
{
    uint64_t step;
    uint64_t pairings;
    uint32_t modified;
    uint32_t kenyon;
    uint32_t avoidance;
    uint32_t attraction;
    float appetitive;
    float aversive;
    float left;
    float right;
    float labile;
    float stable;
    float fatigue;
    float consolidated;
    float forgotten;
    uint32_t eligible;
} fbt_memory;

/* Each experience goes at the same index as its observation. */
FBT_API fbt_status fbt_frame_experiences(fbt_engine *engine, fbt_experience **experiences) FBT_NOEXCEPT;
FBT_API fbt_status fbt_memory_read(fbt_engine *engine, uint64_t brain_id, fbt_memory *reading) FBT_NOEXCEPT;
FBT_API fbt_status fbt_snapshot_start(fbt_engine *engine, uint64_t brain_id, uint32_t loading, fbt_snapshot **snapshot) FBT_NOEXCEPT;
/* FBT_CAPACITY means the save is still pending. The bytes stay valid until fbt_snapshot_free. */
FBT_API fbt_status fbt_snapshot_read(fbt_snapshot *snapshot, const uint8_t **bytes, uint32_t *size) FBT_NOEXCEPT;
FBT_API fbt_status fbt_snapshot_decode(fbt_snapshot *snapshot, const uint8_t *bytes, uint32_t size) FBT_NOEXCEPT;
FBT_API fbt_status fbt_snapshot_install(fbt_engine *engine, fbt_snapshot *snapshot) FBT_NOEXCEPT;
FBT_API void fbt_snapshot_free(fbt_snapshot *snapshot) FBT_NOEXCEPT;

typedef struct fbt_activity fbt_activity;

FBT_API fbt_status fbt_activity_start(fbt_engine *engine, uint64_t brain_id, uint32_t channels, int64_t *body_ids, fbt_activity **activity) FBT_NOEXCEPT;
/* FBT_CAPACITY means the queue is empty. The missed count is cumulative. */
FBT_API fbt_status fbt_activity_read(
    fbt_activity *activity, uint32_t *counts, uint32_t channels, uint64_t *step, uint32_t *steps, uint32_t *missed) FBT_NOEXCEPT;
FBT_API void fbt_activity_free(fbt_activity *activity) FBT_NOEXCEPT;
FBT_API fbt_status fbt_correlate(uint32_t backend, const float *readings, uint32_t channels, uint32_t samples, float *matrix, uint32_t *used) FBT_NOEXCEPT;

FBT_API uint32_t fbt_abi_version(void) FBT_NOEXCEPT;
FBT_API uint32_t fbt_memory_version(void) FBT_NOEXCEPT;
FBT_API uint64_t fbt_build_id(void) FBT_NOEXCEPT;
FBT_API uint32_t fbt_supported_backends(void) FBT_NOEXCEPT;
FBT_API fbt_status fbt_layout(uint32_t type_id, uint32_t *size, uint32_t *alignment) FBT_NOEXCEPT;

FBT_API fbt_status fbt_engine_create(const fbt_engine_config *config, fbt_engine **engine) FBT_NOEXCEPT;
FBT_API fbt_status fbt_engine_configure(fbt_engine *engine, uint32_t backend, uint32_t workers, uint32_t threads) FBT_NOEXCEPT;
FBT_API fbt_status fbt_engine_configure_host(fbt_engine *engine, uint32_t backend, uint32_t workers, uint32_t threads, uint32_t reserve) FBT_NOEXCEPT;
FBT_API fbt_status fbt_engine_schedule(
    fbt_engine *engine, uint32_t backend, uint32_t workers, uint32_t threads, uint32_t reserve, uint32_t gpu_limit, uint64_t *ticket) FBT_NOEXCEPT;
FBT_API fbt_status fbt_schedule_read(fbt_engine *engine, fbt_schedule *schedule) FBT_NOEXCEPT;
/* FBT_WRONG_STATE means the worker missed the timeout. The handle stays valid for another try. */
FBT_API fbt_status fbt_engine_shutdown(fbt_engine *engine, uint32_t timeout_ms) FBT_NOEXCEPT;
FBT_API fbt_status fbt_graph_load(fbt_engine *engine, const char *utf8_path) FBT_NOEXCEPT;

FBT_API fbt_status fbt_brain_create(fbt_engine *engine, const fbt_brain_config *config) FBT_NOEXCEPT;
FBT_API fbt_status fbt_brain_release(fbt_engine *engine, uint64_t brain_id) FBT_NOEXCEPT;
FBT_API fbt_status fbt_brain_rouse(fbt_engine *engine, uint64_t brain_id) FBT_NOEXCEPT;
FBT_API fbt_status fbt_brain_reset(fbt_engine *engine, uint64_t brain_id) FBT_NOEXCEPT;
FBT_API fbt_status fbt_brains_reset_all(fbt_engine *engine) FBT_NOEXCEPT;
FBT_API fbt_status fbt_channel_mute(fbt_engine *engine, uint64_t brain_id, uint32_t muted) FBT_NOEXCEPT;

/* Records stay writable until fbt_frame_submit. A full ring returns FBT_CAPACITY. */
FBT_API fbt_status fbt_frame_begin(fbt_engine *engine, const fbt_frame_header *header, fbt_observation **records, uint32_t *capacity) FBT_NOEXCEPT;
/* Same as fbt_frame_begin but waits for space in the ring. */
FBT_API fbt_status fbt_frame_wait(fbt_engine *engine, const fbt_frame_header *header, fbt_observation **records, uint32_t *capacity) FBT_NOEXCEPT;
FBT_API fbt_status fbt_frame_submit(fbt_engine *engine, uint32_t count) FBT_NOEXCEPT;

/* Records stay readable until fbt_commands_release. */
FBT_API fbt_status fbt_commands_poll(fbt_engine *engine, const fbt_command **records, uint32_t *count, fbt_poll_status *status) FBT_NOEXCEPT;
FBT_API fbt_status fbt_commands_release(fbt_engine *engine) FBT_NOEXCEPT;

FBT_API fbt_status fbt_stats_read(fbt_engine *engine, fbt_stats *stats) FBT_NOEXCEPT;
FBT_API fbt_status fbt_worker_detail(fbt_engine *engine, char *detail, uint32_t capacity) FBT_NOEXCEPT;
FBT_API fbt_status fbt_device_read(fbt_engine *engine, fbt_device *device) FBT_NOEXCEPT;

FBT_API float fbt_exp(float value) FBT_NOEXCEPT;
FBT_API float fbt_log(float value) FBT_NOEXCEPT;
FBT_API float fbt_cos(float value) FBT_NOEXCEPT;
FBT_API float fbt_atan(float value) FBT_NOEXCEPT;
FBT_API float fbt_sqrt(float value) FBT_NOEXCEPT;

#ifdef __cplusplus
}
#endif

#endif
