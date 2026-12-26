#include "checkpoint.hpp"
#include "data_fixture.hpp"
#include "gpu_batch.hpp"
#include "sparse_kernel.hpp"

#include <gtest/gtest.h>

#include <algorithm>
#include <array>
#include <atomic>
#include <barrier>
#include <cstring>
#include <thread>

namespace
{
    using namespace fbt;
    using namespace fbt::gpu;

    struct HostGroup
    {
        std::uint32_t lane;
        std::uint32_t width;
        std::barrier<> *gate;

        std::uint32_t pad(std::uint32_t count) const { return count; }
        bool any(bool value) const { return value; }
        void sync() const { gate->arrive_and_wait(); }

        void add(std::int32_t &slot, std::int32_t amount) const { std::atomic_ref(slot).fetch_add(amount, std::memory_order_relaxed); }
        std::uint32_t merge(std::uint32_t &word, std::uint32_t bits) const { return std::atomic_ref(word).fetch_or(bits, std::memory_order_relaxed); }
        std::uint32_t reserve(std::uint32_t &length, std::uint32_t count) const { return std::atomic_ref(length).fetch_add(count, std::memory_order_relaxed); }
    };

    struct HostTransport final : Transport
    {
        bool unavailable    = false;
        std::uint32_t width = 1;

        Allocation allocate(std::size_t length, bool) override
        {
            if (unavailable)
            {
                throw std::bad_alloc();
            }

            return {{new std::byte[length]{}, std::default_delete<std::byte[]>{}}};
        }

        void upload(void *to, const void *from, std::size_t length) override { std::memcpy(to, from, length); }
        void download(void *to, const void *from, std::size_t length) override { std::memcpy(to, from, length); }
        std::uint64_t allocated() const override { return 0; }

        void execute(const Circuit *graph, const Buffer &inputs, const Buffer &outputs, const Circuit &layout, fbt_device &reading) override
        {
            for (std::uint32_t i = 0; i < reading.batch; ++i)
            {
                const auto &job = *reinterpret_cast<const Job *>(static_cast<const std::byte *>(inputs.host.get()) + layout.input_stride * i);
                auto &count     = *reinterpret_cast<Counters *>(static_cast<std::byte *>(outputs.host.get()) + layout.output_stride * i);
                std::barrier gate(width);
                std::vector<std::jthread> threads;
                for (std::uint32_t lane = 0; lane < width; ++lane)
                {
                    threads.emplace_back(
                        [&, lane]
                        {
                            Kernel<HostGroup> kernel{{lane, width, &gate}, *graph, job, count};
                            kernel.open();
                            gate.arrive_and_wait();
                            for (std::uint32_t window = 0; window < job.windows; ++window)
                            {
                                kernel.advance(window);
                                gate.arrive_and_wait();
                                kernel.deliver(window);
                                gate.arrive_and_wait();
                            }

                            kernel.settle();
                        });
                }
            }
        }
    };

    void same_state(const Brain &cpu, const Brain &batched)
    {
        const auto expected = Checkpoint::capture(cpu);
        const auto actual   = Checkpoint::capture(batched);
        ASSERT_EQ(expected.size(), actual.size());
        const auto difference = std::mismatch(expected.begin(), expected.end(), actual.begin());
        EXPECT_EQ(difference.first - expected.begin(), static_cast<std::ptrdiff_t>(expected.size())) << "first different byte";
    }

    TEST(GpuLayout, ExactFullGraphWithLearningRestoreResetAndAllocationFallback)
    {
        const auto &graph = test::data_graph();
        const auto wiring = *looming_wiring(graph);
        auto driver       = std::make_unique<HostTransport>();
        auto *host        = driver.get();
        Batch batch(std::move(driver), graph, wiring);
        Brain cpu(graph, 901, wiring);
        Brain reference(graph, 777, wiring);
        auto gpu   = std::make_unique<Brain>(graph, 901, wiring);
        auto other = std::make_unique<Brain>(graph, 777, wiring);
        Resident first{};
        Resident second{};
        fbt_device timing{};
        for (std::uint32_t frame = 0; frame < 12; ++frame)
        {
            const auto steps = frame % 3 == 2 ? 36u : 32u;
            const LoomingObservation threat{52, 140, frame < 6 ? -55.0 : 65.0, 1};
            const CrewStimulus cue{0.8, 0.2, frame % 3 == 0, {{17, 2}, frame == 3 ? 3u : 0u, frame == 8 ? 3u : 0u, frame != 5}};
            const auto expected = cpu.advance(threat, steps, cue);
            reference.advance({}, steps);
            std::array<Slice, 2> jobs{Slice{gpu.get(), &first, threat, cue}, Slice{other.get(), &second, {}, {}}};

            host->width = frame % 2 == 0 ? 1 : 4;
            ASSERT_TRUE(batch.advance(jobs, steps, timing));
            EXPECT_EQ(jobs[0].output.thrust, expected.thrust);
            EXPECT_EQ(jobs[0].output.turn, expected.turn);
            EXPECT_EQ(jobs[0].output.approach, expected.approach);
            EXPECT_EQ(jobs[0].output.act_hz, expected.act_hz);
            EXPECT_EQ(gpu->network().total_spikes(), cpu.network().total_spikes());
            EXPECT_EQ(gpu->memory().reading().pairings, cpu.memory().reading().pairings);
            if (frame == 4)
            {
                batch.materialize(*gpu, first);
                same_state(cpu, *gpu);
                gpu = Checkpoint::restore(graph, wiring, 901, Checkpoint::capture(*gpu));
                ASSERT_NE(gpu, nullptr);
                first = {};
            }

            if (frame == 7)
            {
                batch.materialize(*other, second);
                same_state(reference, *other);
                other  = std::make_unique<Brain>(graph, 777, wiring);
                second = {};
            }
        }

        ASSERT_GT(cpu.memory().reading().modified, 0u);
        batch.materialize(*gpu, first);
        same_state(cpu, *gpu);
        Brain fresh(graph, 777, wiring);
        for (const auto steps: {36u, 32u, 32u, 36u})
        {
            fresh.advance({}, steps);
        }

        batch.materialize(*other, second);
        same_state(fresh, *other);

        constexpr double stuck_hum_hz = 5'000.0;
        auto stuck                    = Checkpoint::capture(cpu);
        std::memcpy(stuck.data() + 64, &stuck_hum_hz, sizeof(stuck_hum_hz));
        const auto calmed  = Checkpoint::restore(graph, wiring, 901, stuck);
        const auto batched = Checkpoint::restore(graph, wiring, 901, stuck);
        Resident held{};
        for (std::uint32_t frame = 0; frame < 3; ++frame)
        {
            const auto expected = calmed->advance({}, 32);
            std::array<Slice, 1> job{Slice{batched.get(), &held, {}, {}}};
            ASSERT_TRUE(batch.advance(job, 32, timing));
            EXPECT_EQ(expected.cleared, frame == 0);
            EXPECT_EQ(job[0].output.cleared, expected.cleared);
            EXPECT_EQ(job[0].output.spikes, expected.spikes);
        }

        batch.materialize(*batched, held);
        same_state(*calmed, *batched);

        host->unavailable = true;
        Resident third{};
        std::array<Slice, 3> growth{Slice{gpu.get(), &first, {}, {}}, Slice{other.get(), &second, {}, {}}, Slice{&reference, &third, {}, {}}};

        ASSERT_FALSE(batch.advance(growth, 32, timing));
        EXPECT_FALSE(first.storage);
        EXPECT_FALSE(second.storage);
        same_state(cpu, *gpu);
        cpu.advance({}, 36);
        gpu->advance({}, 36);
        same_state(cpu, *gpu);
    }
}
