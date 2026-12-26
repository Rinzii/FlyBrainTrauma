#include "amx_product.hpp"

#include <ccmath/math/basic/fabs.hpp>
#include <ccmath/math/basic/max.hpp>
#include <ccmath/math/power/sqrt.hpp>

#include <gtest/gtest.h>

#include <algorithm>
#include <cstdint>
#include <random>
#include <vector>

namespace
{
    constexpr float tolerance = 0.00002f;

    enum class Trace
    {
        noisy,
        square
    };

    std::vector<float> unit_rows(std::uint32_t channels, std::uint32_t samples, Trace trace)
    {
        std::mt19937 random(channels * 4099 + samples);
        std::normal_distribution<float> noise;
        std::vector<float> rows(channels * samples);
        for (std::uint32_t i = 0; i < channels; ++i)
        {
            auto *row     = rows.data() + i * samples;
            double length = 0;
            for (std::uint32_t s = 0; s < samples; ++s)
            {
                row[s] = trace == Trace::noisy ? noise(random) : (s / (i + 1)) % 2 == 0 ? 1.0f : -1.0f;
                length += static_cast<double>(row[s]) * row[s];
            }

            std::transform(row, row + samples, row, [&](float value) { return static_cast<float>(value / ccm::sqrt(length)); });
        }

        return rows;
    }

    void expect_same_as_plain(std::uint32_t channels, std::uint32_t samples, Trace trace)
    {
        constexpr float untouched = 7;
        const auto rows           = unit_rows(channels, samples, trace);
        std::vector<float> matrix(channels * channels + 1, untouched);
        ASSERT_TRUE(fbt::activity::amx_product(rows.data(), channels, samples, matrix.data()));

        float worst = 0;
        for (std::uint32_t i = 0; i < channels; ++i)
        {
            for (std::uint32_t j = 0; j <= i; ++j)
            {
                double plain = 0;
                for (std::uint32_t s = 0; s < samples; ++s)
                {
                    plain += static_cast<double>(rows[i * samples + s]) * rows[j * samples + s];
                }

                worst = ccm::max(worst, ccm::abs(matrix[i * channels + j] - static_cast<float>(plain)));
                ASSERT_EQ(matrix[i * channels + j], matrix[j * channels + i]) << i << ", " << j;
            }
        }

        EXPECT_LT(worst, tolerance) << channels << " channels, " << samples << " samples";
        EXPECT_EQ(matrix.back(), untouched);
    }

    class Amx : public testing::Test
    {
    protected:
        void SetUp() override
        {
            float value = 0;
            if (!fbt::activity::amx_product(&value, 1, 1, &value))
            {
                GTEST_SKIP() << "no AMX on this processor";
            }
        }
    };
}

TEST_F(Amx, MatchesThePlainProductAtEverySize)
{
    for (const auto channels: {1u, 2u, 15u, 16u, 17u, 31u, 32u, 33u, 95u, 130u})
    {
        for (const auto samples: {1u, 2u, 3u, 17u, 120u, 255u, 256u, 257u, 4096u})
        {
            expect_same_as_plain(channels, samples, Trace::noisy);
        }
    }

    expect_same_as_plain(512, 120, Trace::noisy);
    expect_same_as_plain(1023, 7, Trace::noisy);
}

TEST_F(Amx, KeepsLongSquareWavesWithinTolerance)
{
    for (const auto samples: {120u, 256u, 3000u, 4095u})
    {
        expect_same_as_plain(40, samples, Trace::square);
    }
}

TEST_F(Amx, WritesNothingWhenThereIsNothingToMultiply)
{
    float matrix = 7;
    EXPECT_TRUE(fbt::activity::amx_product(nullptr, 0, 0, &matrix));
    EXPECT_TRUE(fbt::activity::amx_product(nullptr, 0, 120, &matrix));
    EXPECT_EQ(matrix, 7.0f);
    EXPECT_TRUE(fbt::activity::amx_product(nullptr, 1, 0, &matrix));
    EXPECT_EQ(matrix, 0.0f);
}
