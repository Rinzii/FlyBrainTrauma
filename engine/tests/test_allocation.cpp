#include "brain.hpp"
#include "network.hpp"
#include "tiny_graph.hpp"

#include <gtest/gtest.h>

#include <atomic>
#include <cstdint>
#include <cstdlib>
#include <new>
#include <numeric>
#include <utility>
#include <vector>

using fbt::test::custom_graph;

namespace
{
    std::atomic<bool> counting{false};
    std::atomic<std::size_t> allocations{0};
}

void *operator new(std::size_t size)
{
    if (counting.load(std::memory_order_relaxed))
    {
        allocations.fetch_add(1, std::memory_order_relaxed);
    }

    if (void *block = std::malloc(size == 0 ? 1 : size))
    {
        return block;
    }

    throw std::bad_alloc();
}

void operator delete(void *block) noexcept { std::free(block); }

void operator delete(void *block, std::size_t) noexcept { std::free(block); }

TEST(StepLoop, AllocatesNothingOnceTheNetworkExists)
{
    constexpr std::uint32_t neurons = 10000;
    std::vector<std::vector<std::pair<std::uint32_t, std::uint16_t>>> edges(neurons);
    for (std::uint32_t i = 0; i < neurons; ++i)
    {
        edges[i] = {{(i + 1) % neurons, 3000}};
    }

    const fbt::Graph graph = custom_graph(neurons, edges, std::vector<std::int8_t>(neurons, 1));
    fbt::Network network(graph, 11);
    std::vector<std::uint32_t> everyone(neurons);
    std::iota(everyone.begin(), everyone.end(), 0u);
    network.set_stimulus(everyone, 1000.0);

    allocations = 0;
    counting    = true;
    network.run(400);
    counting = false;
    EXPECT_GT(network.total_spikes(), 4096u * 400u / 2u) << "more spikes per step than the old reserve";
    EXPECT_EQ(allocations.load(), 0u);
}

TEST(StepLoop, BrainAllocatesNothingOnceItExists)
{
    constexpr std::uint32_t neurons = 10000;
    std::vector<std::vector<std::pair<std::uint32_t, std::uint16_t>>> edges(neurons);
    for (std::uint32_t i = 0; i < neurons; ++i)
    {
        edges[i] = {{(i + 1) % neurons, 3000}};
    }

    const fbt::Graph graph = custom_graph(neurons, edges, std::vector<std::int8_t>(neurons, 1));
    fbt::BrainWiring wiring;
    for (std::uint32_t i = 0; i < 4000; ++i)
    {
        wiring.lc4[i % 2].push_back(i);
        wiring.lplc2[i % 2].push_back(4000 + i);
    }

    wiring.giant_fiber = {8000, 8001};
    wiring.turn        = {{{8002}, {8003}}};
    fbt::Brain brain(graph, 11, std::move(wiring));

    allocations = 0;
    counting    = true;
    brain.advance({40.0, 150.0, 20.0, 1.0}, 400);
    brain.advance({40.0, 150.0, -20.0, 1.0}, 400);
    counting = false;
    EXPECT_GT(brain.network().total_spikes(), 0u);
    EXPECT_EQ(allocations.load(), 0u);
}
