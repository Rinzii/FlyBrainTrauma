#include "graph.hpp"

#include <ccmath/math/basic/max.hpp>
#include <ccmath/math/basic/min.hpp>

#include <zlib.h>

#include <algorithm>
#include <cstdint>
#include <cstdio>
#include <cstring>
#include <expected>
#include <fstream>
#include <limits>
#include <print>
#include <span>
#include <string>
#include <vector>

namespace
{
    constexpr std::size_t inflated_size_cap = std::size_t{256} << 20;

    std::expected<std::vector<std::byte>, std::string> gunzip(std::span<const std::byte> compressed)
    {
        // A gzip header and trailer alone take 18 bytes.
        if (compressed.size() < 18 || compressed.size() > std::numeric_limits<uInt>::max())
        {
            return std::unexpected("input is not a gzip member of a supported size");
        }

        // The trailer ends with ISIZE: the inflated length modulo 2^32.
        std::uint32_t declared = 0;
        std::memcpy(&declared, compressed.data() + compressed.size() - 4, sizeof(declared));
        if (declared > inflated_size_cap)
        {
            return std::unexpected("gzip trailer announces more than the cap of 256 MiB");
        }

        std::vector<std::byte> inflated(declared);
        z_stream stream{};
        // Adding 16 to the window bits makes zlib expect a gzip wrapper.
        if (inflateInit2(&stream, 15 + 16) != Z_OK)
        {
            return std::unexpected("zlib refused to start");
        }

        stream.next_in      = const_cast<Bytef *>(reinterpret_cast<const Bytef *>(compressed.data()));
        stream.avail_in     = static_cast<uInt>(compressed.size());
        stream.next_out     = reinterpret_cast<Bytef *>(inflated.data());
        stream.avail_out    = static_cast<uInt>(inflated.size());
        const int result    = inflate(&stream, Z_FINISH);
        const auto produced = stream.total_out;
        const auto leftover = stream.avail_in;
        inflateEnd(&stream);
        if (result != Z_STREAM_END || produced != declared || leftover != 0)
        {
            return std::unexpected("gzip stream did not inflate to exactly the announced size");
        }

        return inflated;
    }
}

int main(int argc, char **argv)
{
    if (argc != 3)
    {
        std::println(stderr, "usage: fbt_convert <input.flyb.gz> <output.fbg>");
        return 2;
    }

    auto compressed = fbt::read_file(argv[1]);
    if (!compressed)
    {
        std::println(stderr, "{}", compressed.error());
        return 1;
    }

    auto inflated = gunzip(*compressed);
    if (!inflated)
    {
        std::println(stderr, "{}", inflated.error());
        return 1;
    }

    auto graph = fbt::parse_flyb(*inflated);
    if (!graph)
    {
        std::println(stderr, "FLYB check failed: {}", graph.error());
        return 1;
    }

    std::uint64_t synapses = 0;
    std::uint16_t largest  = 0;
    std::uint16_t smallest = 0xffff;
    for (std::uint16_t count: graph->weight)
    {
        synapses += count;
        largest  = ccm::max(largest, count);
        smallest = ccm::min(smallest, count);
    }

    const auto positive = std::ranges::count(graph->sign, std::int8_t{1});
    const auto negative = std::ranges::count(graph->sign, std::int8_t{-1});

    const std::vector<std::byte> file = fbt::serialize_graph(*graph);
    {
        std::ofstream out(argv[2], std::ios::binary | std::ios::trunc);
        out.write(reinterpret_cast<const char *>(file.data()), static_cast<std::streamsize>(file.size()));
        if (!out)
        {
            std::println(stderr, "cannot write {}", argv[2]);
            return 1;
        }
    }

    const auto written  = fbt::read_file(argv[2]);
    const auto reloaded = written ? fbt::deserialize_graph(*written) : std::unexpected(written.error());
    if (!reloaded)
    {
        std::println(stderr, "written file does not load back: {}", reloaded.error());
        return 1;
    }

    const bool same = reloaded->row_ptr == graph->row_ptr && reloaded->post_idx == graph->post_idx && reloaded->weight == graph->weight &&
                      reloaded->sign == graph->sign && reloaded->body_id == graph->body_id;
    if (!same)
    {
        std::println(stderr, "written file differs from the parsed graph");
        return 1;
    }

    std::println("input bytes {} inflated {}", compressed->size(), inflated->size());
    std::println("neurons {} connections {} synapses {}", graph->neuron_count, graph->edge_count, synapses);
    std::println("signs positive {} negative {}", positive, negative);
    std::println("synapses per connection min {} max {}", smallest, largest);
    std::println("types {} sides {}", graph->types.size(), graph->sides.size());
    std::println("output bytes {}", file.size());
    std::println("source checksum fnv1a64 {:#018x}", graph->source_checksum);
    std::println("graph checksum fnv1a64 {:#018x}", reloaded->checksum);

    return 0;
}
