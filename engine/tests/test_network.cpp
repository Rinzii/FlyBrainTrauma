#include "model.hpp"
#include "network.hpp"
#include "rng.hpp"
#include "tiny_graph.hpp"

#include <gtest/gtest.h>

#include <algorithm>
#include <cstdint>
#include <vector>

using fbt::test::custom_graph;

namespace
{
    std::vector<std::uint32_t> run_and_record_spike_steps(fbt::Network &network, std::uint32_t neuron, std::uint32_t steps)
    {
        std::vector<std::uint32_t> spike_steps;
        for (std::uint32_t s = 0; s < steps; ++s)
        {
            network.step();
            for (std::uint32_t spiked: network.last_step_spikes())
            {
                if (spiked == neuron)
                {
                    spike_steps.push_back(s);
                }
            }
        }

        return spike_steps;
    }
}

TEST(KeyedGenerator, IsAPureFunctionOfSeedStepAndNeuron)
{
    const std::uint64_t key = fbt::rng::step_key(7, 100);
    EXPECT_EQ(fbt::rng::uniform(key, 5), fbt::rng::uniform(fbt::rng::step_key(7, 100), 5));
    EXPECT_NE(fbt::rng::uniform(key, 5), fbt::rng::uniform(key, 6));
    EXPECT_NE(fbt::rng::uniform(key, 5), fbt::rng::uniform(fbt::rng::step_key(7, 101), 5));
    EXPECT_NE(fbt::rng::uniform(key, 5), fbt::rng::uniform(fbt::rng::step_key(8, 100), 5));
    double sum      = 0.0;
    float smallest  = 1.0f;
    float largest   = 0.0f;
    const int draws = 200000;
    for (int i = 0; i < draws; ++i)
    {
        const float u = fbt::rng::uniform(fbt::rng::step_key(3, static_cast<std::uint64_t>(i) / 100), static_cast<std::uint32_t>(i % 100));
        sum += u;
        smallest = std::min(smallest, u);
        largest  = std::max(largest, u);
    }

    EXPECT_GE(smallest, 0.0f);
    EXPECT_LT(largest, 1.0f);
    EXPECT_NEAR(sum / draws, 0.5, 0.003);
}

TEST(Network, StaysSilentWithNoInput)
{
    const fbt::Graph graph = custom_graph(3, {{{1, 50}}, {{2, 50}}, {}}, {1, 1, 1});
    fbt::Network network(graph, 1);
    network.run(2000);
    EXPECT_EQ(network.total_spikes(), 0u);
    EXPECT_EQ(network.active_count(), 0u);
    EXPECT_EQ(network.step_index(), 2000u);
}

TEST(Network, PoissonDrivenNeuronFiresNearItsRequestedRate)
{
    const fbt::Graph graph = custom_graph(1, {{}}, {1});
    fbt::Network network(graph, 11);
    const std::vector<std::uint32_t> driven{0};
    network.set_stimulus(driven, 100.0);
    network.run(20000);
    EXPECT_GT(network.total_spikes(), 850u) << "about 1000 spikes in 10 s at 100 Hz";
    EXPECT_LT(network.total_spikes(), 1150u) << "about 1000 spikes in 10 s at 100 Hz";
}

TEST(Network, StrongConnectionDrivesItsTargetExactlyOneDelayLater)
{
    const fbt::Graph graph = custom_graph(2, {{{1, 3000}}, {}}, {1, 1});
    fbt::Network network(graph, 1);
    const std::vector<std::uint32_t> source{0};
    network.set_stimulus(source, 1.0e9);
    network.step();
    network.clear_stimuli();
    ASSERT_EQ(network.last_step_spikes().size(), 1u);
    EXPECT_EQ(network.last_step_spikes()[0], 0u) << "source fires in step 0";
    const auto target_steps = run_and_record_spike_steps(network, 1, 400);
    ASSERT_EQ(target_steps.size(), 1u) << "target fires once";
    EXPECT_EQ(target_steps[0] + 1, static_cast<std::uint32_t>(fbt::model::delay_steps)) << "target fires in step 4";
    EXPECT_EQ(network.active_count(), 0u) << "everything idles afterwards";
}

TEST(Network, WeakConnectionIntegratesWithoutFiring)
{
    const fbt::Graph graph = custom_graph(2, {{{1, 100}}, {}}, {1, 1});
    fbt::Network network(graph, 1);
    const std::vector<std::uint32_t> source{0};
    network.set_stimulus(source, 1.0e9);
    network.step();
    network.clear_stimuli();
    network.run(8);
    EXPECT_GT(network.membrane(1), fbt::model::v_rest + 0.1f) << "target depolarized";
    network.run(400);
    EXPECT_EQ(network.total_spikes(), 1u) << "only the source fired";
}

TEST(Network, RefractoryPeriodCapsTheThresholdFiringRate)
{
    const fbt::Graph graph = custom_graph(2, {{{1, 3000}}, {}}, {1, 1});
    fbt::Network network(graph, 1);
    const std::vector<std::uint32_t> source{0};
    network.set_stimulus(source, 1.0e9);
    const auto target_steps = run_and_record_spike_steps(network, 1, 400);
    EXPECT_GE(target_steps.size(), 95u);
    EXPECT_LE(target_steps.size(), 100u);
    for (std::size_t k = 1; k < target_steps.size(); ++k)
    {
        EXPECT_GE(target_steps[k] - target_steps[k - 1], static_cast<std::uint32_t>(fbt::model::refractory_steps)) << "spike " << k;
    }
}

TEST(Network, PreservesTheLastSubthresholdStepBetweenInputs)
{
    const auto graph = custom_graph(3, {{{2, 7}}, {{2, 333}}, {}}, {1, 1, 1});
    fbt::Network network(graph, 401);
    const std::uint32_t first[]{0};
    network.set_stimulus(first, 2000.0);
    network.step();
    network.clear_stimuli();
    network.run(10);

    const std::uint32_t second[]{1};
    network.set_stimulus(second, 2000.0);
    network.step();
    network.clear_stimuli();
    network.run(10);
    EXPECT_EQ(network.membrane(2), -45.00000762939453125f);
    EXPECT_EQ(network.spikes(2), 0u);

    network.step();
    EXPECT_EQ(network.spikes(2), 1u);
}

TEST(Network, EqualExcitationAndInhibitionArrivingTogetherCancel)
{
    const fbt::Graph graph = custom_graph(3, {{{2, 3000}}, {{2, 3000}}, {}}, {1, -1, 1});
    fbt::Network network(graph, 1);
    const std::vector<std::uint32_t> sources{0, 1};
    network.set_stimulus(sources, 1.0e9);
    network.step();
    network.clear_stimuli();
    network.run(400);
    EXPECT_EQ(network.spikes(2), 0u) << "target stays silent";
    EXPECT_EQ(network.active_count(), 0u) << "pending input canceled and everything idles";
}

TEST(Network, CountsClearAndRunsAreDeterministicPerSeed)
{
    const fbt::Graph graph = custom_graph(4, {{{1, 2000}, {2, 2000}}, {{3, 2000}}, {{3, 2000}}, {}}, {1, 1, 1, 1});
    auto run               = [&](std::uint64_t seed)
    {
        fbt::Network network(graph, seed);
        const std::vector<std::uint32_t> source{0};
        network.set_stimulus(source, 150.0);
        network.run(2000);

        return network.total_spikes();
    };

    EXPECT_EQ(run(5), run(5));
    EXPECT_TRUE(run(5) != run(6) || run(5) != run(7)) << "different seeds differ";

    fbt::Network network(graph, 9);
    const std::vector<std::uint32_t> source{0};
    const std::vector<std::uint32_t> pair{1, 2};
    network.set_stimulus(source, 150.0);
    network.run(200);
    EXPECT_EQ(network.spikes(pair), network.spikes(1) + network.spikes(2));
    EXPECT_GT(network.spikes(0), 0u);
    network.clear_counts();
    EXPECT_EQ(network.spikes(0), 0u);
    EXPECT_EQ(network.spikes(pair), 0u);
}
