#pragma once

#include "brain.hpp"

namespace fbt
{
    using Upgrade = std::vector<std::byte> (*)(std::span<const std::byte> state);
    std::vector<std::byte> upgrade(std::span<const std::byte> state, std::uint32_t version, std::span<const Upgrade> steps);

    class Checkpoint
    {
    public:
        static std::vector<std::byte> capture(const Brain &brain);
        static std::unique_ptr<Brain> restore(const Graph &graph, const BrainWiring &wiring, std::uint64_t seed, std::span<const std::byte> bytes);
    };
}
