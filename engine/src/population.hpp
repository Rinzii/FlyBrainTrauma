#pragma once

#include "graph.hpp"

#include <cstdint>
#include <expected>
#include <string>
#include <string_view>
#include <vector>

namespace fbt
{
    std::expected<std::vector<std::uint32_t>, std::string> resolve_population(const Graph &graph, std::string_view spec);
}
