#include "fbt.h"

uint32_t c_view_size(uint32_t type_id)
{
    switch (type_id)
    {
        case FBT_TYPE_OBSERVATION: return sizeof(fbt_observation);
        case FBT_TYPE_COMMAND: return sizeof(fbt_command);
        case FBT_TYPE_FRAME_HEADER: return sizeof(fbt_frame_header);
        case FBT_TYPE_ENGINE_CONFIG: return sizeof(fbt_engine_config);
        case FBT_TYPE_BRAIN_CONFIG: return sizeof(fbt_brain_config);
        case FBT_TYPE_STATS: return sizeof(fbt_stats);
        case FBT_TYPE_POLL_STATUS: return sizeof(fbt_poll_status);
        default: return 0;
    }
}

uint32_t c_view_alignment(uint32_t type_id)
{
    switch (type_id)
    {
        case FBT_TYPE_OBSERVATION: return _Alignof(fbt_observation);
        case FBT_TYPE_COMMAND: return _Alignof(fbt_command);
        case FBT_TYPE_FRAME_HEADER: return _Alignof(fbt_frame_header);
        case FBT_TYPE_ENGINE_CONFIG: return _Alignof(fbt_engine_config);
        case FBT_TYPE_BRAIN_CONFIG: return _Alignof(fbt_brain_config);
        case FBT_TYPE_STATS: return _Alignof(fbt_stats);
        case FBT_TYPE_POLL_STATUS: return _Alignof(fbt_poll_status);
        default: return 0;
    }
}
