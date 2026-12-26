#include "looming.hpp"

#include <ccmath/math/expo/exp.hpp>
#include <ccmath/math/power/pow.hpp>

#include <gtest/gtest.h>

#include <bit>
#include <cstdint>

namespace
{
    double hill_reference(double x) { return ccm::pow(x, 1.5) / (ccm::pow(0.2, 1.5) + ccm::pow(x, 1.5)); }
}

TEST(LoomingDrive, IsSilentWithoutExpansion)
{
    for (double expansion: {0.0, -30.0})
    {
        const fbt::LoomingDrive drive = fbt::looming_drive(40.0, expansion, 10.0, 1.0);
        EXPECT_EQ(drive.lc4_hz, 0.0) << expansion;
        EXPECT_EQ(drive.lplc2_hz, 0.0) << expansion;
    }
}

TEST(LoomingDrive, PicksTheSideFromTheBearingSign)
{
    EXPECT_EQ(fbt::looming_drive(30.0, 100.0, 0.0, 1.0).side, fbt::Side::right);
    EXPECT_EQ(fbt::looming_drive(30.0, 100.0, 15.0, 1.0).side, fbt::Side::right);
    EXPECT_EQ(fbt::looming_drive(30.0, 100.0, -0.5, 1.0).side, fbt::Side::left);
}

TEST(LoomingDrive, FollowsTheDesignLaw)
{
    const double size             = 45.0;
    const double expansion        = 120.0;
    const double contrast         = 0.8;
    const fbt::LoomingDrive drive = fbt::looming_drive(size, expansion, 20.0, contrast);
    const double speed_term       = contrast * expansion / (expansion + 200.0);
    const double z                = (size - 60.0) / 25.0;
    const double size_term        = contrast * ccm::exp(-0.5 * z * z);
    EXPECT_NEAR(drive.lc4_hz, 200.0 * hill_reference(speed_term), 1e-9);
    EXPECT_NEAR(drive.lplc2_hz, 200.0 * hill_reference(size_term), 1e-9);
}

TEST(LoomingDrive, ReachesHalfTheMaximumAtTheHillConstant)
{
    EXPECT_NEAR(fbt::looming_drive(60.0, 50.0, 1.0, 1.0).lc4_hz, 100.0, 1e-9) << "expansion 50 gives a speed term of 0.2";
}

TEST(LoomingDrive, PeaksAtSixtyDegreesForLplc2)
{
    const double peak = fbt::looming_drive(60.0, 10.0, 1.0, 1.0).lplc2_hz;
    EXPECT_NEAR(peak, 200.0 * hill_reference(1.0), 1e-9);
    EXPECT_GT(peak, fbt::looming_drive(40.0, 10.0, 1.0, 1.0).lplc2_hz);
    EXPECT_GT(peak, fbt::looming_drive(80.0, 10.0, 1.0, 1.0).lplc2_hz);
}

TEST(LoomingDrive, ClampsContrastToZeroAndOne)
{
    EXPECT_EQ(fbt::looming_drive(60.0, 100.0, 1.0, 1.7).lc4_hz, fbt::looming_drive(60.0, 100.0, 1.0, 1.0).lc4_hz);
    EXPECT_EQ(fbt::looming_drive(60.0, 100.0, 1.0, -0.3).lc4_hz, 0.0);
    EXPECT_EQ(fbt::looming_drive(60.0, 100.0, 1.0, -0.3).lplc2_hz, 0.0);
}

TEST(LoomingDrive, GivesTheSameBitsOnEveryBuild)
{
    const fbt::LoomingDrive drive = fbt::looming_drive(37.5, 85.0, -12.0, 0.9);
    EXPECT_EQ(drive.side, fbt::Side::left);
    EXPECT_EQ(std::bit_cast<std::uint64_t>(drive.lc4_hz), 0x405e6ddc4cffb8ebull);
    EXPECT_EQ(std::bit_cast<std::uint64_t>(drive.lplc2_hz), 0x4064f7b48253530cull);
}

TEST(LoomingDrive, FloorsRatesBelowOneHundredthOfAHertz)
{
    const fbt::LoomingDrive drive = fbt::looming_drive(60.0, 100.0, 1.0, 1e-6);
    EXPECT_EQ(drive.lc4_hz, 0.0);
    EXPECT_EQ(drive.lplc2_hz, 0.0);
}
