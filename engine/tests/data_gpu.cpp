#include "checkpoint.hpp"
#include "data_fixture.hpp"
#include "gpu_batch.hpp"
#include "sparse_kernel.hpp"

#include <algorithm>
#include <array>
#include <barrier>
#include <bit>
#include <cstring>
#include <thread>

namespace
{
    using namespace fbt;
    using namespace fbt::gpu;

    template<std::uint32_t Width>
    struct HostGroup
    {
        static constexpr auto width = Width;
        std::uint32_t lane;
        std::barrier<> *gate;

        void sync() const
        {
            if constexpr (Width > 1)
            {
                gate->arrive_and_wait();
            }
        }

        void sync_tile() const { sync(); }

        Prefix scan(std::uint32_t *sums, std::uint32_t value) const
        {
            if constexpr (Width == 1)
            {
                return {0, value};
            }

            sync();
            sums[lane] = value;
            sync();
            Prefix prefix{};
            for (std::uint32_t i = 0; i < Width; ++i)
            {
                prefix.total += sums[i];
                prefix.before += i < lane ? sums[i] : 0;
            }

            return prefix;
        }

        Prefix flags(std::uint32_t *sums, bool a, bool b) const { return scan(sums, static_cast<std::uint32_t>(a) + (static_cast<std::uint32_t>(b) << 16)); }
    };

    struct HostTransport final : Transport
    {
        bool unavailable = false;
        bool split       = false;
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
                auto *job    = reinterpret_cast<const Job *>(static_cast<const std::byte *>(inputs.host.get()) + layout.input_stride * i);
                auto *gains  = reinterpret_cast<const float *>(job + 1);
                auto *drives = reinterpret_cast<const Drive *>(gains + layout.gains);
                auto *out    = reinterpret_cast<Counters *>(static_cast<std::byte *>(outputs.host.get()) + layout.output_stride * i);
                Scratch<1> scratch{};
                Kernel<HostGroup<1>> kernel{{0, nullptr}, scratch, *graph, state(job->storage, graph->neurons), job->plastic ? gains : nullptr, job->before};
                auto *readings = reinterpret_cast<std::uint32_t *>(out + 1);

                if (split)
                {
                    kernel.start(*job, drives);
                    for (std::uint32_t step = 0; step < job->steps; ++step)
                    {
                        const auto in = static_cast<std::uint32_t>((job->step + step) % ring);
                        for (std::uint32_t tile = 0; tile < 256; tile += 32)
                        {
                            Integration{*graph, kernel.net}.sweep(tile, 256, kernel.count.active, in);
                        }

                        kernel.step(*job, drives, readings);
                    }
                }
                else
                {
                    kernel.run(*job, drives, readings);
                }

                *out = kernel.count;
            }
        }
    };

    void same_state(const Brain &cpu, const Brain &batched)
    {
        const auto expected = Checkpoint::canonical(cpu);
        const auto actual   = Checkpoint::canonical(batched);
        ASSERT_EQ(expected.size(), actual.size());
        const auto difference = std::mismatch(expected.begin(), expected.end(), actual.begin());
        EXPECT_EQ(difference.first - expected.begin(), static_cast<std::ptrdiff_t>(expected.size())) << "first different canonical byte";
    }

    TEST(GpuLayout, DecaysSubnormalCurrentsWithoutFlushingOrChangingTheSign)
    {
        for (std::uint32_t magnitude = 1; magnitude <= 0x1000000u; ++magnitude)
        {
            const auto bits      = magnitude | ((magnitude & 1u) << 31);
            const float current  = std::bit_cast<float>(bits);
            const float expected = current * model::synaptic_decay;
            const float observed = decay_current(current, 0.0f, model::synaptic_decay, false);
            if (std::bit_cast<std::uint32_t>(expected) != std::bit_cast<std::uint32_t>(observed))
            {
                FAIL() << "wrong decay at " << bits;
            }
        }

        const float tiny = std::bit_cast<float>(0x80523ef4u);
        EXPECT_EQ(std::bit_cast<std::uint32_t>(decay_current(tiny, 0.0f, model::synaptic_decay, true)), 0x80523ef4u);
        EXPECT_EQ(decay_current(tiny, 0.25f, model::synaptic_decay, false), (tiny + 0.25f) * model::synaptic_decay);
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
            const auto steps = frame % 3 == 2 ? 34u : 33u;
            const LoomingObservation threat{52, 140, frame < 6 ? -55.0 : 65.0, 1};
            const CrewStimulus cue{0.8, 0.2, frame % 3 == 0, {{17, 2}, frame == 3 ? 3u : 0u, frame == 8 ? 3u : 0u, frame != 5}};
            const auto expected = cpu.advance(threat, steps, cue);
            reference.advance({}, steps);
            std::array<Slice, 2> jobs{Slice{gpu.get(), &first, threat, cue}, Slice{other.get(), &second, {}, {}}};

            host->split = frame % 2 == 0;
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
        fresh.advance({}, 34);
        fresh.advance({}, 33);
        fresh.advance({}, 33);
        fresh.advance({}, 34);
        batch.materialize(*other, second);
        same_state(fresh, *other);

        host->unavailable = true;
        Resident third{};
        std::array<Slice, 3> growth{Slice{gpu.get(), &first, {}, {}}, Slice{other.get(), &second, {}, {}}, Slice{&reference, &third, {}, {}}};

        ASSERT_FALSE(batch.advance(growth, 33, timing));
        EXPECT_FALSE(first.storage);
        EXPECT_FALSE(second.storage);
        same_state(cpu, *gpu);
        cpu.advance({}, 34);
        gpu->advance({}, 34);
        same_state(cpu, *gpu);
    }

    TEST(GpuLayout, RejectsCheckpointWithUnwiredDrive)
    {
        const auto &graph = test::data_graph();
        const auto wiring = *looming_wiring(graph);
        auto changed      = wiring;
        changed.lc10d[0].push_back(wiring.giant_fiber.front());
        Brain other(graph, 190, changed);
        other.advance({}, 1, {1.0, 0.0, false});
        const auto saved = Checkpoint::capture(other);
        EXPECT_EQ(Checkpoint::restore(graph, wiring, 190, saved), nullptr);
        EXPECT_NE(Checkpoint::restore(graph, changed, 190, saved), nullptr);
    }

    TEST(GpuLayout, ParallelCollisionsPreserveTargetActivationAndSummationOrder)
    {
        constexpr std::uint32_t n     = 24;
        constexpr std::uint32_t width = 8;
        std::array<Row, n> rows{};
        std::array<std::uint32_t, 12> edges{};
        std::array<Drive, 3> drives{};
        for (std::uint32_t i = 0; i < drives.size(); ++i)
        {
            rows[i]   = {i * 4, 4, missing, i == 1 ? -0.17875f : 0.17875f};
            drives[i] = {i, {.repeats = 1}};
            for (std::uint32_t j = 0; j < 4; ++j)
            {
                edges[i * 4 + j] = (j % 2 == 0 ? 4u : 12u) | ((i + j + 1) << neuron_bits);
            }
        }

        const Circuit circuit{rows.data(),
            edges.data(),
            nullptr,
            n,
            0,
            0,
            0,
            0,
            4,
            4,
            -52,
            -52,
            -45,
            0.02f,
            model::membrane_decay,
            model::synaptic_decay,
            model::synaptic_coupling};
        Job job{};
        job.steps  = 1;
        job.forced = 3;
        std::vector<std::uint64_t> image(storage_size(n) / sizeof(std::uint64_t));
        auto net = state(image.data(), n);
        std::fill_n(net.slot, n, missing);
        Scratch<width> scratch{};
        std::barrier gate(width);
        std::array<Counters, width> counters{};
        std::vector<std::jthread> workers;
        for (std::uint32_t lane = 0; lane < width; ++lane)
        {
            workers.emplace_back(
                [&, lane]
                {
                    Kernel<HostGroup<width>> kernel{{lane, &gate}, scratch, circuit, net, nullptr, {}};
                    kernel.run(job, drives.data(), nullptr);
                    counters[lane] = kernel.count;
                });
        }

        workers.clear();
        for (auto c: counters)
        {
            EXPECT_EQ(c.active, 5u);
            EXPECT_EQ(c.spikes, 3u);
            EXPECT_EQ(c.counted, 3u);
        }

        EXPECT_EQ(net.order[4], 0u);
        EXPECT_EQ(net.order[12], 1u);
        EXPECT_EQ(net.order[0], 2u);
        EXPECT_EQ(net.order[1], 3u);
        EXPECT_EQ(net.order[2], 4u);

        for (std::uint32_t id: {4u, 12u})
        {
            float sum = 0;
            for (std::size_t i = 0; i < edges.size(); ++i)
            {
                if ((edges[i] & target_mask) == id)
                {
                    sum += rows[i / 4].scale * static_cast<float>(edges[i] >> neuron_bits);
                }
            }

            EXPECT_EQ(net.delay[4 * n + id], sum);
        }
    }
}
