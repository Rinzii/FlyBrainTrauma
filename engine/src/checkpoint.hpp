#pragma once

#include "brain.hpp"

namespace fbt
{
    class Checkpoint
    {
    public:
        static std::vector<std::byte> capture(const Brain &brain);
        static std::vector<std::byte> canonical(const Brain &brain);
        static std::unique_ptr<Brain> restore(const Graph &graph, const BrainWiring &wiring, std::uint64_t seed, std::span<const std::byte> bytes);
    };
}
