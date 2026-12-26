#include "looming.hpp"

#include <ccmath/ext/clamp.hpp>
#include <ccmath/math/expo/exp.hpp>
#include <ccmath/math/power/sqrt.hpp>


namespace fbt
{
    namespace
    {
        constexpr double max_rate_hz              = 200.0;
        constexpr double expansion_half_deg_per_s = 200.0;
        constexpr double size_mean_deg            = 60.0;
        constexpr double size_sigma_deg           = 25.0;
        constexpr double hill_constant            = 0.2;
        constexpr double hill_constant_power      = hill_constant * ccm::sqrt(hill_constant);
        constexpr double rate_floor_hz            = 0.01;

        // Hill curve with exponent 1.5 and half point hill_constant.
        double hill(double x)
        {
            const double x_power = x * ccm::sqrt(x);

            return x_power / (hill_constant_power + x_power);
        }

        double floored(double rate_hz) { return rate_hz < rate_floor_hz ? 0.0 : rate_hz; }
    }

    LoomingDrive looming_drive(double size_deg, double expansion_deg_per_s, double bearing_deg, double contrast)
    {
        LoomingDrive drive;
        drive.side = bearing_deg >= 0.0 ? Side::right : Side::left;
        if (expansion_deg_per_s <= 0.0)
        {
            return drive;
        }

        const double clamped    = ccm::ext::clamp(contrast, 0.0, 1.0);
        const double speed_term = clamped * expansion_deg_per_s / (expansion_deg_per_s + expansion_half_deg_per_s);
        const double z          = (size_deg - size_mean_deg) / size_sigma_deg;
        const double size_term  = clamped * ccm::exp(-0.5 * z * z);
        drive.lc4_hz            = floored(max_rate_hz * hill(speed_term));
        drive.lplc2_hz          = floored(max_rate_hz * hill(size_term));

        return drive;
    }
}
