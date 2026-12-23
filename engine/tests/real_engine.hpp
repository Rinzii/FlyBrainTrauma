#pragma once

#include "data_fixture.hpp"
#include "fbt.h"

#include <gtest/gtest.h>

#include <chrono>
#include <cstdint>
#include <print>
#include <thread>

class RealEngine : public testing::Test
{
protected:
    static constexpr std::uint64_t brain_id    = 1;
    static constexpr std::uint64_t body_handle = 7;
    static constexpr std::uint32_t binding     = 1;
    static constexpr std::uint32_t slice_steps = FBT_MAX_STEPS_PER_FRAME;

    using milliseconds = std::chrono::duration<double, std::milli>;
    void SetUp() override
    {
        const fbt_engine_config config{FBT_ABI_VERSION, FBT_BACKEND_SCALAR, 4, 8, 16};
        ASSERT_EQ(fbt_engine_create(&config, &m_engine), FBT_OK);
        ASSERT_EQ(fbt_graph_load(m_engine, fbt::path_utf8(fbt::test::data_graph_path()).c_str()), FBT_OK);

        const fbt_brain_config brain{brain_id, body_handle, 20260903, binding, 0};
        const auto start = std::chrono::steady_clock::now();
        ASSERT_EQ(fbt_brain_create(m_engine, &brain), FBT_OK);
        std::println("brain create {:.1f} ms", milliseconds(std::chrono::steady_clock::now() - start).count());
    }

    void TearDown() override
    {
        if (m_engine != nullptr)
        {
            EXPECT_EQ(fbt_engine_shutdown(m_engine, 30000), FBT_OK);
        }
    }

    fbt_stats stats_after_one_slice()
    {
        fbt_stats stats{};
        const auto deadline = std::chrono::steady_clock::now() + std::chrono::seconds(30);

        do
        {
            std::this_thread::sleep_for(std::chrono::milliseconds(1));
            EXPECT_EQ(fbt_stats_read(m_engine, &stats), FBT_OK);
        }
        while (stats.steps_completed < slice_steps && std::chrono::steady_clock::now() < deadline);

        EXPECT_EQ(stats.steps_completed, slice_steps);
        return stats;
    }

    fbt_status submit(std::uint64_t update)
    {
        const fbt_frame_header header{update, 1, slice_steps};
        fbt_observation *records = nullptr;
        std::uint32_t capacity   = 0;
        const fbt_status begun   = fbt_frame_begin(m_engine, &header, &records, &capacity);
        if (begun != FBT_OK)
        {
            return begun;
        }

        records[0] = {brain_id, body_handle, binding, 0, FBT_OBSERVATION_LOOMING, {40.0f, 150.0f, 20.0f, 1.0f, 0.0f, 0.0f}};

        return fbt_frame_submit(m_engine, 1);
    }

    fbt_engine *m_engine = nullptr;
};
