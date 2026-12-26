#include "fbt.h"
#include "graph.hpp"
#include "tiny_graph.hpp"

#include <gtest/gtest.h>

#include <algorithm>
#include <bit>
#include <chrono>
#include <cstddef>
#include <cstdint>
#include <filesystem>
#include <fstream>
#include <iterator>
#include <limits>
#include <span>
#include <string>
#include <thread>
#include <vector>

#if defined(_WIN32)
    #include <process.h>
#else
    #include <unistd.h>
#endif

using fbt::test::custom_graph;

extern "C" std::uint32_t c_view_size(std::uint32_t type_id);
extern "C" std::uint32_t c_view_alignment(std::uint32_t type_id);

static_assert(FBT_ABI_VERSION == 1u);
static_assert(sizeof(fbt_observation) == 48);
static_assert(offsetof(fbt_observation, binding_version) == 16);
static_assert(offsetof(fbt_observation, slot) == 20);
static_assert(offsetof(fbt_observation, kind) == 22);
static_assert(offsetof(fbt_observation, values) == 24);
static_assert(sizeof(fbt_command) == 112);
static_assert(offsetof(fbt_command, neural_step) == 16);
static_assert(offsetof(fbt_command, update_index) == 32);
static_assert(offsetof(fbt_command, round_epoch) == 40);
static_assert(offsetof(fbt_command, slot) == 48);
static_assert(offsetof(fbt_command, flags) == 52);
static_assert(offsetof(fbt_command, thrust) == 56);
static_assert(offsetof(fbt_command, turn) == 60);
static_assert(offsetof(fbt_command, lc4_hz) == 64);
static_assert(offsetof(fbt_command, lplc2_hz) == 72);
static_assert(offsetof(fbt_command, giant_fiber_spikes) == 80);
static_assert(offsetof(fbt_command, turn_spikes) == 84);
static_assert(offsetof(fbt_command, slice_spikes) == 92);
static_assert(offsetof(fbt_command, slice_steps) == 96);
static_assert(offsetof(fbt_command, slice_wall_ms) == 100);
static_assert(offsetof(fbt_command, approach) == 104);
static_assert(offsetof(fbt_command, act_hz) == 108);
static_assert(sizeof(fbt_frame_header) == 16);
static_assert(sizeof(fbt_engine_config) == 20);
static_assert(offsetof(fbt_engine_config, backend) == 4);
static_assert(sizeof(fbt_brain_config) == 32);
static_assert(sizeof(fbt_poll_status) == 32);
static_assert(sizeof(fbt_stats) == 96);

namespace
{
    constexpr std::uint64_t brain_id    = 1;
    constexpr std::uint64_t body_handle = 42;
    constexpr std::uint32_t binding     = 3;
    constexpr std::uint32_t round_epoch = 5;
    constexpr std::uint32_t slice_steps = 400;
    constexpr float right_bearing       = 20.0f;
    constexpr float left_bearing        = -20.0f;

    // Each pair lists the left neuron first.
    fbt::Graph named_escape_graph()
    {
        constexpr std::uint32_t neurons = 19;
        fbt::Graph graph                = custom_graph(neurons,
            {{{4, 3000}, {6, 3000}},
                {{5, 3000}, {7, 3000}},
                {{4, 3000}, {6, 3000}},
                {{5, 3000}, {7, 3000}},
                {},
                {},
                {},
                {},
                // LC10d feeds DNa02. Sugar feeds MN9.
                {{10, 3000}},
                {{11, 3000}},
                {},
                {},
                {{18, 3000}},
                {{18, 3000}},
                {{18, 3000}},
                {{18, 3000}},
                {{18, 3000}},
                {{18, 3000}},
                {}},
            std::vector<std::int8_t>(neurons, 1));
        graph.types                     = {"LC4", "LPLC2", "DNp01", "DNp04", "LC10d", "DNa02", "LB3b", "LB3c", "PhG1a", "PhG1b", "PhG1c", "LgLG3", "MN9"};
        graph.type_idx                  = {0, 0, 1, 1, 2, 2, 3, 3, 4, 4, 5, 5, 6, 7, 8, 9, 10, 11, 12};
        graph.sides    = {"L", "R"};
        graph.side_idx                  = {0, 1, 0, 1, 0, 1, 0, 1, 0, 1, 0, 1, 0, 1, 0, 1, 0, 1, 0};

        return graph;
    }

    int process_id()
    {
#if defined(_WIN32)
        return ::_getpid();
#else
        return ::getpid();
#endif
    }

    class GraphFile
    {
    public:
        GraphFile() : m_path(std::filesystem::temp_directory_path() / ("fbt_abi_" + std::to_string(process_id())))
        {
            m_path += u8"-\u03b1.fbg";

            const std::vector<std::byte> bytes = fbt::serialize_graph(named_escape_graph());
            std::ofstream(m_path, std::ios::binary).write(reinterpret_cast<const char *>(bytes.data()), static_cast<std::streamsize>(bytes.size()));
        }

        ~GraphFile() { std::filesystem::remove(m_path); }

        std::string path() const { return fbt::path_utf8(m_path); }

    private:
        std::filesystem::path m_path;
    };

    fbt_observation looming(float bearing_deg, std::uint64_t body = body_handle)
    {
        fbt_observation record{};
        record.brain_id                                = brain_id;
        record.body_handle                             = body;
        record.binding_version                         = binding;
        record.kind                                    = FBT_OBSERVATION_LOOMING;
        record.values[FBT_LOOMING_SIZE_DEG]            = 40.0f;
        record.values[FBT_LOOMING_EXPANSION_DEG_PER_S] = 150.0f;
        record.values[FBT_LOOMING_BEARING_DEG]         = bearing_deg;
        record.values[FBT_LOOMING_CONTRAST]            = 1.0f;

        return record;
    }

    fbt_engine_config engine_config(std::uint32_t frame_capacity = 4, std::uint32_t command_capacity = 16)
    {
        return {FBT_ABI_VERSION, FBT_BACKEND_SCALAR, frame_capacity, 8, command_capacity};
    }

    fbt_observation crew(float left, float right)
    {
        fbt_observation record{brain_id, body_handle, binding, 0, FBT_OBSERVATION_CREW, {}};
        record.values[FBT_CREW_LEFT_STRENGTH]  = left;
        record.values[FBT_CREW_RIGHT_STRENGTH] = right;

        return record;
    }
}

class AbiEngine : public testing::Test
{
protected:
    void SetUp() override
    {
        const fbt_engine_config config = engine_config();
        ASSERT_EQ(fbt_engine_create(&config, &m_engine), FBT_OK);
        ASSERT_EQ(fbt_graph_load(m_engine, m_graph.path().c_str()), FBT_OK);
        const fbt_brain_config brain{brain_id, body_handle, 7, binding, 0};
        ASSERT_EQ(fbt_brain_create(m_engine, &brain), FBT_OK);
    }

    void TearDown() override
    {
        if (m_engine != nullptr)
        {
            EXPECT_EQ(fbt_engine_shutdown(m_engine, 5000), FBT_OK);
        }
    }

    fbt_status submit(std::uint64_t update, std::span<const fbt_observation> records, std::uint32_t steps = slice_steps)
    {
        const fbt_frame_header header{update, round_epoch, steps};
        fbt_observation *slots = nullptr;
        std::uint32_t capacity = 0;
        const fbt_status begun = fbt_frame_begin(m_engine, &header, &slots, &capacity);
        if (begun != FBT_OK)
        {
            return begun;
        }

        EXPECT_GE(capacity, records.size());
        std::copy(records.begin(), records.end(), slots);

        return fbt_frame_submit(m_engine, static_cast<std::uint32_t>(records.size()));
    }

    fbt_status submit_one(std::uint64_t update, const fbt_observation &record) { return submit(update, std::span<const fbt_observation>(&record, 1)); }

    std::vector<fbt_command> collect(std::size_t wanted, fbt_poll_status *last_status = nullptr)
    {
        std::vector<fbt_command> commands;
        const auto deadline = std::chrono::steady_clock::now() + std::chrono::seconds(5);
        while (commands.size() < wanted && std::chrono::steady_clock::now() < deadline)
        {
            const fbt_command *records = nullptr;
            std::uint32_t count        = 0;
            fbt_poll_status status{};
            if (fbt_commands_poll(m_engine, &records, &count, &status) == FBT_OK)
            {
                commands.insert(commands.end(), records, records + count);
                EXPECT_EQ(fbt_commands_release(m_engine), FBT_OK);
                if (last_status != nullptr)
                {
                    *last_status = status;
                }
            }

            std::this_thread::sleep_for(std::chrono::milliseconds(1));
        }

        return commands;
    }

    fbt_stats stats()
    {
        fbt_stats read{};
        EXPECT_EQ(fbt_stats_read(m_engine, &read), FBT_OK);

        return read;
    }

    GraphFile m_graph;
    fbt_engine *m_engine = nullptr;
};

TEST(AbiLayout, ReportsTheSizeAndAlignmentOfEveryRecord)
{
    struct Expected
    {
        std::uint32_t type;
        std::size_t size;
        std::size_t alignment;
    };

    const Expected expected[] = {
        {FBT_TYPE_OBSERVATION, sizeof(fbt_observation), alignof(fbt_observation)},
        {FBT_TYPE_COMMAND, sizeof(fbt_command), alignof(fbt_command)},
        {FBT_TYPE_FRAME_HEADER, sizeof(fbt_frame_header), alignof(fbt_frame_header)},
        {FBT_TYPE_ENGINE_CONFIG, sizeof(fbt_engine_config), alignof(fbt_engine_config)},
        {FBT_TYPE_BRAIN_CONFIG, sizeof(fbt_brain_config), alignof(fbt_brain_config)},
        {FBT_TYPE_STATS, sizeof(fbt_stats), alignof(fbt_stats)},
        {FBT_TYPE_POLL_STATUS, sizeof(fbt_poll_status), alignof(fbt_poll_status)},
    };
    for (const Expected &record: expected)
    {
        std::uint32_t size      = 0;
        std::uint32_t alignment = 0;
        ASSERT_EQ(fbt_layout(record.type, &size, &alignment), FBT_OK) << record.type;
        EXPECT_EQ(size, record.size) << record.type;
        EXPECT_EQ(alignment, record.alignment) << record.type;
        EXPECT_EQ(c_view_size(record.type), size) << "C sees type " << record.type << " differently";
        EXPECT_EQ(c_view_alignment(record.type), alignment) << "C sees type " << record.type << " differently";
    }

    std::uint32_t size      = 0;
    std::uint32_t alignment = 0;
    EXPECT_EQ(fbt_layout(99, &size, &alignment), FBT_BAD_ARGUMENT);
    EXPECT_EQ(fbt_layout(FBT_TYPE_COMMAND, nullptr, &alignment), FBT_BAD_ARGUMENT);
}

TEST(Abi, ReportsItsVersionAndBuild)
{
    EXPECT_EQ(fbt_abi_version(), FBT_ABI_VERSION);
    EXPECT_NE(fbt_build_id(), 0u);
}

TEST(Abi, ListsOnlyBackendsThisMachineCanOpen)
{
    const auto found = fbt_supported_backends();
    EXPECT_NE(found & (1u << FBT_BACKEND_SCALAR), 0u);
    const auto discrete = (1u << FBT_BACKEND_HIP) | (1u << FBT_BACKEND_CUDA);
    EXPECT_EQ(found & ~((1u << FBT_BACKEND_SCALAR) | (1u << FBT_BACKEND_METAL) | discrete), 0u);
    EXPECT_FALSE((found & (1u << FBT_BACKEND_METAL)) && (found & discrete));
}

TEST(Abi, MathGivesTheSameBitsOnEveryPlatform)
{
    const auto bits = [](float value) { return std::bit_cast<std::uint32_t>(value); };

    EXPECT_EQ(bits(fbt_exp(-1.25f)), 0x3e92b0c2u);
    EXPECT_EQ(bits(fbt_exp(0.7f)), 0x4000e153u);
    EXPECT_EQ(bits(fbt_exp(3.3f)), 0x41d8e6afu);
    EXPECT_EQ(bits(fbt_log(0.3f)), 0xbf9a1bc8u);
    EXPECT_EQ(bits(fbt_log(8.0f)), 0x40051592u);
    EXPECT_EQ(bits(fbt_log(41.5f)), 0x406e71c3u);
    EXPECT_EQ(bits(fbt_cos(0.4f)), 0x3f6bcaa7u);
    EXPECT_EQ(bits(fbt_cos(2.9f)), 0xbf7890b7u);
    EXPECT_EQ(bits(fbt_cos(6.1f)), 0x3f7bb77bu);
    EXPECT_EQ(bits(fbt_atan(0.2f)), 0x3e4a2210u);
    EXPECT_EQ(bits(fbt_atan(1.7f)), 0x3f850052u);
    EXPECT_EQ(bits(fbt_atan(12.5f)), 0x3fbed7fcu);
    EXPECT_EQ(bits(fbt_sqrt(0.3f)), 0x3f0c378cu);
    EXPECT_EQ(bits(fbt_sqrt(2.0f)), 0x3fb504f3u);
    EXPECT_EQ(bits(fbt_sqrt(1234.5f)), 0x420c8ab4u);
}

TEST(Abi, RejectsBadConfigsAndHandles)
{
    fbt_engine *engine                      = nullptr;
    const fbt_engine_config wrong_abi       = {FBT_ABI_VERSION + 1, FBT_BACKEND_SCALAR, 4, 8, 16};
    const fbt_engine_config no_frames       = engine_config(0);
    const fbt_engine_config no_commands     = engine_config(4, 0);
    const fbt_engine_config no_backend      = {FBT_ABI_VERSION, 0, 4, 8, 16};
    const fbt_engine_config unknown_backend = {FBT_ABI_VERSION, 99, 4, 8, 16};
    EXPECT_EQ(fbt_engine_create(&wrong_abi, &engine), FBT_VERSION_MISMATCH);
    EXPECT_EQ(fbt_engine_create(&no_frames, &engine), FBT_BAD_ARGUMENT);
    EXPECT_EQ(fbt_engine_create(&no_commands, &engine), FBT_BAD_ARGUMENT);
    EXPECT_EQ(fbt_engine_create(&no_backend, &engine), FBT_UNSUPPORTED);
    EXPECT_EQ(fbt_engine_create(&unknown_backend, &engine), FBT_UNSUPPORTED);
    EXPECT_EQ(fbt_engine_create(nullptr, &engine), FBT_BAD_ARGUMENT);
    EXPECT_EQ(engine, nullptr);

    fbt_engine *stranger = reinterpret_cast<fbt_engine *>(&engine);
    fbt_stats stats{};
    EXPECT_EQ(fbt_stats_read(stranger, &stats), FBT_BAD_HANDLE);
    EXPECT_EQ(fbt_frame_submit(stranger, 0), FBT_BAD_HANDLE);
    EXPECT_EQ(fbt_engine_shutdown(nullptr, 0), FBT_BAD_HANDLE);
}

TEST(Abi, ChecksSettingsBeforeChangingTheDevice)
{
    const auto config  = engine_config();
    fbt_engine *engine = nullptr;
    ASSERT_EQ(fbt_engine_create(&config, &engine), FBT_OK);
    EXPECT_EQ(fbt_engine_configure(nullptr, FBT_BACKEND_SCALAR, 0, 0), FBT_BAD_HANDLE);
    EXPECT_EQ(fbt_engine_configure(engine, FBT_BACKEND_SCALAR, 1, 0), FBT_OK);
    EXPECT_EQ(fbt_engine_configure(engine, 0, 2, 256), FBT_UNSUPPORTED);
    EXPECT_EQ(fbt_engine_configure(engine, FBT_BACKEND_CUDA + 1, 2, 256), FBT_UNSUPPORTED);
    EXPECT_EQ(fbt_engine_configure(engine, FBT_BACKEND_CUDA, 2, 384), FBT_BAD_ARGUMENT);
    EXPECT_EQ(fbt_engine_configure(engine, FBT_BACKEND_HIP, 513, 256), FBT_BAD_ARGUMENT);
    EXPECT_EQ(fbt_engine_configure(engine, FBT_BACKEND_METAL, 2, 384), FBT_BAD_ARGUMENT);
    EXPECT_EQ(fbt_engine_configure_host(engine, FBT_BACKEND_AUTO, 2, 256, 76), FBT_BAD_ARGUMENT);
    EXPECT_EQ(fbt_engine_configure_host(engine, FBT_BACKEND_SCALAR, 1, 0, 75), FBT_OK);

    fbt_device device{};
    EXPECT_EQ(fbt_device_read(engine, &device), FBT_OK);
    EXPECT_EQ(device.requested, FBT_BACKEND_SCALAR);
    EXPECT_EQ(device.threads, 1u);
    EXPECT_EQ(fbt_engine_shutdown(engine, 5000), FBT_OK);
}

TEST(Abi, NeedsAGraphThatCarriesTheMotorMapBeforeABrain)
{
    fbt_engine *engine             = nullptr;
    const fbt_engine_config config = engine_config();
    ASSERT_EQ(fbt_engine_create(&config, &engine), FBT_OK);
    const fbt_brain_config brain{brain_id, body_handle, 7, binding, 0};
    EXPECT_EQ(fbt_brain_create(engine, &brain), FBT_WRONG_STATE);

    const GraphFile graph;
    EXPECT_EQ(fbt_graph_load(engine, (graph.path() + ".missing").c_str()), FBT_BAD_ARGUMENT);
    EXPECT_EQ(fbt_graph_load(engine, nullptr), FBT_BAD_ARGUMENT);
    EXPECT_EQ(fbt_graph_load(engine, graph.path().c_str()), FBT_OK);
    EXPECT_EQ(fbt_engine_shutdown(engine, 5000), FBT_OK);
}

TEST_F(AbiEngine, TurnsAFrameIntoACommand)
{
    ASSERT_EQ(submit_one(9, looming(right_bearing)), FBT_OK);
    const std::vector<fbt_command> commands = collect(1);
    ASSERT_EQ(commands.size(), 1u);
    const fbt_command &command = commands[0];
    EXPECT_EQ(command.brain_id, brain_id);
    EXPECT_EQ(command.body_handle, body_handle);
    EXPECT_EQ(command.binding_version, binding);
    EXPECT_EQ(command.round_epoch, round_epoch);
    EXPECT_EQ(command.update_index, 9u);
    EXPECT_EQ(command.kind, FBT_COMMAND_SWIM);
    EXPECT_EQ(command.flags, 0u);
    EXPECT_EQ(command.sequence, 1u);
    EXPECT_EQ(command.neural_step, slice_steps);
    EXPECT_EQ(command.slice_steps, slice_steps);
    EXPECT_EQ(command.thrust, 1.0f);
    EXPECT_LT(command.turn, 0.0f) << "a threat on the right turns the body left";
    EXPECT_GT(command.lc4_hz[1], 0.0f);
    EXPECT_EQ(command.lc4_hz[0], 0.0f);
    EXPECT_GT(command.giant_fiber_spikes, 0u);
    EXPECT_GT(command.turn_spikes[1], 0u);
    EXPECT_EQ(command.turn_spikes[0], 0u);
    EXPECT_GE(command.slice_spikes, command.giant_fiber_spikes + command.turn_spikes[1]);
    EXPECT_GE(command.slice_wall_ms, 0.0f);
}

TEST_F(AbiEngine, TurnsAwayFromALeftThreat)
{
    ASSERT_EQ(submit_one(0, looming(left_bearing)), FBT_OK);
    const std::vector<fbt_command> commands = collect(1);
    ASSERT_EQ(commands.size(), 1u);
    EXPECT_GT(commands[0].turn, 0.0f);
}

TEST_F(AbiEngine, RoutesCrewStimuliToTheMotorChannels)
{
    ASSERT_EQ(submit_one(0, crew(0.0f, 0.0f)), FBT_OK);
    ASSERT_EQ(submit_one(1, crew(1.0f, 0.1f)), FBT_OK);
    ASSERT_EQ(submit_one(2, crew(0.1f, 1.0f)), FBT_OK);

    auto contact = crew(0.0f, 0.0f);
    contact.kind = FBT_OBSERVATION_CONTACT;
    ASSERT_EQ(submit_one(3, contact), FBT_OK);

    const auto commands = collect(4);
    ASSERT_EQ(commands.size(), 4u);
    EXPECT_EQ(stats().records_rejected, 0u);
    EXPECT_EQ(commands[0].slice_spikes, 0u);
    EXPECT_LT(commands[1].approach, 0.0f);
    EXPECT_GT(commands[2].approach, 0.0f);
    EXPECT_EQ(commands[2].act_hz, 0.0f);
    EXPECT_GT(commands[3].act_hz, 20.0f);
    EXPECT_EQ(commands[3].thrust, 0.0f);
}

TEST_F(AbiEngine, ContactPreservesVisionAndLooming)
{
    auto record                           = looming(right_bearing);
    record.values[FBT_CREW_LEFT_STRENGTH] = 1.0f;
    ASSERT_EQ(submit_one(0, record), FBT_OK);

    record.kind = FBT_OBSERVATION_CONTACT;
    ASSERT_EQ(submit_one(1, record), FBT_OK);

    const auto commands = collect(2);
    ASSERT_EQ(commands.size(), 2u);
    EXPECT_EQ(commands[0].approach, 0.0f);
    EXPECT_LT(commands[1].approach, 0.0f);
    EXPECT_EQ(commands[0].act_hz, 0.0f);
    EXPECT_GT(commands[1].act_hz, 20.0f);
    EXPECT_EQ(commands[1].thrust, 1.0f);
    EXPECT_LT(commands[1].turn, 0.0f);
}

TEST_F(AbiEngine, RejectsInvalidCrewStrengths)
{
    fbt_observation records[] = {crew(-0.1f, 0.0f), crew(1.1f, 0.0f), crew(0.0f, -0.1f), crew(0.0f, 1.1f), crew(0.0f, std::numeric_limits<float>::quiet_NaN())};
    ASSERT_EQ(submit(0, records), FBT_OK);

    for (auto &record: records)
    {
        record.kind = FBT_OBSERVATION_CONTACT;
    }

    ASSERT_EQ(submit(1, records), FBT_OK);
    const auto commands = collect(2);
    ASSERT_EQ(commands.size(), 2u);
    EXPECT_EQ(stats().records_rejected, 2 * std::size(records));

    for (const auto &command: commands)
    {
        EXPECT_EQ(command.flags, static_cast<std::uint32_t>(FBT_COMMAND_FLAG_SILENT_INPUT));
        EXPECT_EQ(command.slice_spikes, 0u);
    }
}

TEST_F(AbiEngine, RejectsRecordsThatDoNotMatchTheBinding)
{
    fbt_observation wrong_body                         = looming(right_bearing, body_handle + 1);
    fbt_observation wrong_kind                         = looming(right_bearing);
    wrong_kind.kind                                    = 99;
    fbt_observation not_finite                         = looming(right_bearing);
    not_finite.values[FBT_LOOMING_EXPANSION_DEG_PER_S] = std::numeric_limits<float>::quiet_NaN();
    fbt_observation too_bright                         = looming(right_bearing);
    too_bright.values[FBT_LOOMING_CONTRAST]            = 1.5f;
    fbt_observation stranger                           = looming(right_bearing);
    stranger.brain_id                                  = brain_id + 1;

    const fbt_observation records[] = {wrong_body, wrong_kind, not_finite, too_bright, stranger};
    ASSERT_EQ(submit(0, records), FBT_OK);
    const std::vector<fbt_command> commands = collect(1);
    ASSERT_EQ(commands.size(), 1u);
    EXPECT_EQ(commands[0].flags, static_cast<std::uint32_t>(FBT_COMMAND_FLAG_SILENT_INPUT));
    EXPECT_EQ(commands[0].thrust, 0.0f);
    EXPECT_EQ(stats().records_rejected, 5u);
}

TEST_F(AbiEngine, RousingABrainDischargesItOnce)
{
    ASSERT_EQ(fbt_brain_rouse(m_engine, brain_id), FBT_OK);
    ASSERT_EQ(submit_one(0, looming(right_bearing)), FBT_OK);
    std::vector<fbt_command> commands = collect(1);
    ASSERT_EQ(commands.size(), 1u);
    EXPECT_EQ(commands[0].flags & FBT_COMMAND_FLAG_DISCHARGED, static_cast<std::uint32_t>(FBT_COMMAND_FLAG_DISCHARGED));

    ASSERT_EQ(submit_one(1, looming(right_bearing)), FBT_OK);
    commands = collect(1);
    ASSERT_EQ(commands.size(), 1u);
    EXPECT_EQ(commands[0].flags & FBT_COMMAND_FLAG_DISCHARGED, 0u);
    EXPECT_EQ(fbt_brain_rouse(m_engine, brain_id + 1), FBT_BAD_ARGUMENT);
}

TEST_F(AbiEngine, MutedBrainCommandsNothingUntilUnmuted)
{
    ASSERT_EQ(fbt_channel_mute(m_engine, brain_id, 1), FBT_OK);
    ASSERT_EQ(submit_one(0, looming(right_bearing)), FBT_OK);
    std::vector<fbt_command> commands = collect(1);
    ASSERT_EQ(commands.size(), 1u);
    EXPECT_EQ(commands[0].flags, static_cast<std::uint32_t>(FBT_COMMAND_FLAG_MUTED));
    EXPECT_EQ(commands[0].thrust, 0.0f);
    EXPECT_EQ(commands[0].turn, 0.0f);
    EXPECT_GT(commands[0].giant_fiber_spikes, 0u) << "the brain still runs";

    ASSERT_EQ(fbt_channel_mute(m_engine, brain_id, 0), FBT_OK);
    ASSERT_EQ(submit_one(1, looming(right_bearing)), FBT_OK);
    commands = collect(1);
    ASSERT_EQ(commands.size(), 1u);
    EXPECT_EQ(commands[0].flags, 0u);
    EXPECT_EQ(commands[0].thrust, 1.0f);
    EXPECT_EQ(fbt_channel_mute(m_engine, brain_id + 1, 1), FBT_BAD_ARGUMENT);
}

TEST_F(AbiEngine, RefusesMalformedFrames)
{
    const fbt_observation record = looming(right_bearing);
    EXPECT_EQ(submit(0, std::span<const fbt_observation>(&record, 1), 0), FBT_BAD_ARGUMENT);
    EXPECT_EQ(submit(0, std::span<const fbt_observation>(&record, 1), FBT_MAX_STEPS_PER_FRAME + 1), FBT_BAD_ARGUMENT);
    EXPECT_EQ(fbt_frame_submit(m_engine, 0), FBT_WRONG_STATE);

    const fbt_frame_header header{0, round_epoch, slice_steps};
    fbt_observation *slots = nullptr;
    std::uint32_t capacity = 0;
    ASSERT_EQ(fbt_frame_begin(m_engine, &header, &slots, &capacity), FBT_OK);
    EXPECT_EQ(fbt_frame_begin(m_engine, &header, &slots, &capacity), FBT_WRONG_STATE);
    EXPECT_EQ(fbt_frame_submit(m_engine, capacity + 1), FBT_BAD_ARGUMENT);
    EXPECT_EQ(fbt_frame_submit(m_engine, 0), FBT_WRONG_STATE) << "a refused submit ends the frame";
    EXPECT_EQ(stats().frames_submitted, 0u);
}

TEST_F(AbiEngine, PollMustBeReleasedBeforeTheNextOne)
{
    const fbt_command *records = nullptr;
    std::uint32_t count        = 0;
    fbt_poll_status status{};
    EXPECT_EQ(fbt_commands_release(m_engine), FBT_WRONG_STATE);
    ASSERT_EQ(fbt_commands_poll(m_engine, &records, &count, &status), FBT_OK);
    EXPECT_EQ(count, 0u);
    EXPECT_EQ(fbt_commands_poll(m_engine, &records, &count, &status), FBT_WRONG_STATE);
    EXPECT_EQ(fbt_commands_release(m_engine), FBT_OK);
}

TEST_F(AbiEngine, ReportsLagUntilTheWorkerCatchesUp)
{
    for (std::uint64_t update = 0; update < 3; ++update)
    {
        ASSERT_EQ(submit_one(update, looming(right_bearing)), FBT_OK);
    }

    fbt_poll_status status{};
    const std::vector<fbt_command> commands = collect(3, &status);
    ASSERT_EQ(commands.size(), 3u);
    for (std::size_t i = 0; i < commands.size(); ++i)
    {
        EXPECT_EQ(commands[i].sequence, i + 1);
        EXPECT_EQ(commands[i].update_index, i);
        EXPECT_EQ(commands[i].neural_step, (i + 1) * slice_steps);
    }

    EXPECT_EQ(status.lag_steps, 0u);
    EXPECT_EQ(status.queued_frames, 0u);
    EXPECT_EQ(status.newest_update_index, 2u);
}

TEST_F(AbiEngine, KeepsTheNewestCommandsWhenNobodyPolls)
{
    for (std::uint64_t update = 0; update < 20; ++update)
    {
        while (submit_one(update, looming(right_bearing)) == FBT_CAPACITY)
        {
            std::this_thread::sleep_for(std::chrono::milliseconds(1));
        }
    }

    const auto deadline = std::chrono::steady_clock::now() + std::chrono::seconds(5);
    while (stats().steps_completed < 20u * slice_steps && std::chrono::steady_clock::now() < deadline)
    {
        std::this_thread::sleep_for(std::chrono::milliseconds(1));
    }

    const std::vector<fbt_command> commands = collect(16);
    ASSERT_EQ(commands.size(), 16u);
    EXPECT_EQ(commands.front().sequence, 5u);
    EXPECT_EQ(commands.back().sequence, 20u);
    EXPECT_EQ(stats().commands_dropped, 4u);
}

TEST_F(AbiEngine, ReleasedBrainStopsCommanding)
{
    EXPECT_EQ(fbt_brain_release(m_engine, brain_id + 1), FBT_BAD_ARGUMENT);
    ASSERT_EQ(fbt_brain_release(m_engine, brain_id), FBT_OK);
    ASSERT_EQ(submit_one(0, looming(right_bearing)), FBT_OK);

    const auto deadline = std::chrono::steady_clock::now() + std::chrono::seconds(5);
    while (stats().steps_completed < slice_steps && std::chrono::steady_clock::now() < deadline)
    {
        std::this_thread::sleep_for(std::chrono::milliseconds(1));
    }

    const fbt_command *records = nullptr;
    std::uint32_t count        = 0;
    fbt_poll_status status{};
    ASSERT_EQ(fbt_commands_poll(m_engine, &records, &count, &status), FBT_OK);
    EXPECT_EQ(count, 0u);
    EXPECT_EQ(fbt_commands_release(m_engine), FBT_OK);
    EXPECT_EQ(stats().records_rejected, 1u);
    const fbt_brain_config again{brain_id, body_handle, 7, binding, 0};
    EXPECT_EQ(fbt_brain_create(m_engine, &again), FBT_OK) << "a released id can be bound again";
}

TEST_F(AbiEngine, RejectsABadBrainConfig)
{
    const fbt_brain_config duplicate{brain_id, body_handle, 7, binding, 0};
    const fbt_brain_config reserved_set{brain_id + 1, body_handle, 7, binding, 1};
    EXPECT_EQ(fbt_brain_create(m_engine, &duplicate), FBT_BAD_ARGUMENT);
    EXPECT_EQ(fbt_brain_create(m_engine, &reserved_set), FBT_BAD_ARGUMENT);
    EXPECT_EQ(fbt_brain_create(m_engine, nullptr), FBT_BAD_ARGUMENT);
    EXPECT_EQ(fbt_channel_mute(m_engine, brain_id, 2), FBT_BAD_ARGUMENT);
}

TEST_F(AbiEngine, LoadsItsGraphOnce) { EXPECT_EQ(fbt_graph_load(m_engine, m_graph.path().c_str()), FBT_WRONG_STATE); }

TEST_F(AbiEngine, ShutsDownWithFramesQueued)
{
    for (std::uint64_t update = 0; update < 4; ++update)
    {
        ASSERT_EQ(submit_one(update, looming(right_bearing)), FBT_OK);
    }

    ASSERT_EQ(fbt_engine_shutdown(m_engine, 5000), FBT_OK);
    m_engine = nullptr;
}

TEST_F(AbiEngine, CountsTheTraffic)
{
    ASSERT_EQ(submit_one(0, looming(right_bearing)), FBT_OK);
    ASSERT_EQ(collect(1).size(), 1u);
    const fbt_stats read = stats();
    EXPECT_EQ(read.frames_submitted, 1u);
    EXPECT_EQ(read.slices_completed, 1u);
    EXPECT_EQ(read.commands_published, 1u);
    EXPECT_EQ(read.steps_owed, slice_steps);
    EXPECT_EQ(read.steps_completed, slice_steps);
    EXPECT_NE(read.graph_checksum, 0u);
    EXPECT_NE(read.motor_map_hash, 0u);
    EXPECT_GE(read.slice_wall_ms_max, 0.0);
}

TEST_F(AbiEngine, ShutdownInvalidatesTheHandle)
{
    ASSERT_EQ(fbt_engine_shutdown(m_engine, 5000), FBT_OK);
    fbt_stats read{};
    EXPECT_EQ(fbt_stats_read(m_engine, &read), FBT_BAD_HANDLE);
    m_engine = nullptr;
}
