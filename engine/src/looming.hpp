#pragma once

#include <cstdint>

namespace fbt
{
    enum class Side : std::uint8_t
    {
        left  = 0,
        right = 1,
    };

    struct LoomingDrive
    {
        Side side       = Side::right;
        double lc4_hz   = 0.0;
        double lplc2_hz = 0.0;
    };

    LoomingDrive looming_drive(double size_deg, double expansion_deg_per_s, double bearing_deg, double contrast);
}
