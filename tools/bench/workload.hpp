#pragma once

#include "fbt.h"
#include "model.hpp"

#include <cstdint>
#include <string_view>

namespace fbt::workload
{
    inline constexpr std::uint64_t fps = 60;

    inline std::uint64_t steps(std::uint64_t frames) { return frames * fbt::model::steps_per_second / fps / fbt::window_steps * fbt::window_steps; }

    inline fbt_observation stimulus(std::string_view mode, std::uint64_t frame, std::uint64_t i)
    {
        fbt_observation observation{i + 1, i + 1001, 1, 0, FBT_OBSERVATION_CREW, {}};
        const auto phase = (frame / 15 + i * 7 + 8) % 20;
        if (mode == "idle" || (mode == "mixed" && phase < 5))
        {
            return observation;
        }

        const bool left = (i + frame / 300) % 2 == 0;
        if (mode == "stress" || (mode == "mixed" && phase == 19))
        {
            observation.values[FBT_LOOMING_SIZE_DEG]            = mode == "stress" ? 60.0f : 40.0f;
            observation.values[FBT_LOOMING_EXPANSION_DEG_PER_S] = mode == "stress" ? 2000.0f : 150.0f;
            observation.values[FBT_LOOMING_BEARING_DEG]         = left ? -30.0f : 30.0f;
            observation.values[FBT_LOOMING_CONTRAST]            = 1.0f;
        }

        if (mode == "stress" || (mode == "mixed" && phase >= 15 && phase < 19))
        {
            observation.kind                            = FBT_OBSERVATION_CONTACT;
            observation.values[FBT_CREW_LEFT_STRENGTH]  = 1.0f;
            observation.values[FBT_CREW_RIGHT_STRENGTH] = mode == "stress" ? 1.0f : 0.5f;
        }
        else if (mode == "seek" || phase < 15)
        {
            observation.values[left ? FBT_CREW_LEFT_STRENGTH : FBT_CREW_RIGHT_STRENGTH] = 1.0f;
        }

        return observation;
    }
}
