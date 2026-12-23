#include "model.hpp"

#include <gtest/gtest.h>

#include <bit>
#include <cstdint>

static_assert(std::bit_cast<std::uint32_t>(fbt::model::membrane_decay) == 0x3f79ade9u);
static_assert(std::bit_cast<std::uint32_t>(fbt::model::synaptic_decay) == 0x3f67a36du);
static_assert(std::bit_cast<std::uint32_t>(fbt::model::synaptic_coupling) == 0x3cc06fd8u);
static_assert(std::bit_cast<std::uint32_t>(fbt::model::weight_per_synapse) == 0x3e370a3du);
static_assert(fbt::model::delay_steps == 4);
static_assert(fbt::model::refractory_steps == 4);

TEST(ModelConstants, MatchTheReferenceAtHalfAMillisecond)
{
    EXPECT_EQ(fbt::model::v_rest, -52.0f);
    EXPECT_EQ(fbt::model::v_threshold, -45.0f);
    EXPECT_EQ(fbt::model::v_reset, -52.0f);
    EXPECT_EQ(fbt::model::idle_epsilon, 0.02f);
    EXPECT_EQ(fbt::model::steps_per_second, 2000);
}
