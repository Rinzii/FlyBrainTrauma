#pragma once

#include <cstddef>
#include <cstdint>
#include <expected>
#include <filesystem>
#include <span>
#include <string>
#include <string_view>
#include <vector>

namespace fbt
{
    inline constexpr std::uint64_t fnv_offset_basis = 0xcbf29ce484222325ull;

    std::uint64_t fnv1a(std::span<const std::byte> bytes, std::uint64_t hash = fnv_offset_basis);

    struct Graph
    {
        std::uint32_t neuron_count = 0;
        std::uint32_t edge_count   = 0;
        std::vector<std::int64_t> body_id;
        std::vector<std::int8_t> sign;
        std::vector<std::uint32_t> row_ptr;
        std::vector<std::uint32_t> post_idx;
        std::vector<std::uint16_t> weight;
        std::vector<std::uint32_t> type_idx;
        std::vector<std::uint8_t> superclass_idx;
        std::vector<std::uint8_t> class_idx;
        std::vector<std::uint16_t> subclass_idx;
        std::vector<std::uint8_t> nt_idx;
        std::vector<std::uint8_t> side_idx;
        std::vector<std::uint8_t> nerve_idx;
        std::vector<std::string> types;
        std::vector<std::string> superclasses;
        std::vector<std::string> classes;
        std::vector<std::string> subclasses;
        std::vector<std::string> nts;
        std::vector<std::string> sides;
        std::vector<std::string> nerves;
        std::uint64_t checksum        = 0;
        std::uint64_t source_checksum = 0;

        std::string_view type_name(std::uint32_t neuron) const { return types[type_idx[neuron]]; }
        std::string_view superclass_name(std::uint32_t neuron) const { return superclasses[superclass_idx[neuron]]; }
        std::string_view class_name(std::uint32_t neuron) const { return classes[class_idx[neuron]]; }
        std::string_view subclass_name(std::uint32_t neuron) const { return subclasses[subclass_idx[neuron]]; }
        std::string_view nt_name(std::uint32_t neuron) const { return nts[nt_idx[neuron]]; }
        std::string_view side_name(std::uint32_t neuron) const { return sides[side_idx[neuron]]; }
        std::string_view nerve_name(std::uint32_t neuron) const { return nerves[nerve_idx[neuron]]; }
    };

    std::expected<void, std::string> validate_graph(const Graph &graph);
    std::expected<Graph, std::string> parse_flyb(std::span<const std::byte> bytes);
    std::vector<std::byte> serialize_graph(const Graph &graph);
    std::expected<Graph, std::string> deserialize_graph(std::span<const std::byte> file);
    void settle_signs(Graph &graph);
    std::string path_utf8(const std::filesystem::path &path);
    std::expected<std::vector<std::byte>, std::string> read_file(const std::filesystem::path &path);
    std::expected<Graph, std::string> load_graph_file(const std::filesystem::path &path);
}
