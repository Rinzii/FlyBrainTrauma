#include "graph.hpp"
#include "tiny_graph.hpp"

#include <gtest/gtest.h>

#include <cstdint>
#include <filesystem>
#include <vector>

using fbt::test::make_flyb;
using fbt::test::TinyFlyb;

TEST(Flyb, ParsesTheFieldsAHandWrittenBufferDeclares)
{
    const auto graph = fbt::parse_flyb(make_flyb({}));
    ASSERT_TRUE(graph.has_value()) << graph.error();
    EXPECT_EQ(graph->neuron_count, 3u);
    EXPECT_EQ(graph->edge_count, 3u);
    EXPECT_EQ(graph->body_id[2], 30);
    EXPECT_EQ(graph->weight[1], 60000) << "weight read as unsigned 16 bits";
    EXPECT_EQ(graph->sign[1], -1);
    EXPECT_EQ(graph->row_ptr[1], 2u);
    EXPECT_EQ(graph->row_ptr[3], 3u);
    EXPECT_EQ(graph->post_idx[2], 0u);
    EXPECT_EQ(graph->type_name(2), "DNp01");
    EXPECT_EQ(graph->side_name(1), "R");
    EXPECT_EQ(graph->superclass_name(0), "visual_projection");
    EXPECT_EQ(graph->nerve_name(1), "ADMN");
    EXPECT_EQ(graph->subclass_name(0), "lobula");
}

TEST(Flyb, RejectsAnEdgeCountThatDisagreesWithTheRowOffsets)
{
    TinyFlyb spec;
    spec.row_ptr = {0, 2, 2, 2};
    EXPECT_FALSE(fbt::parse_flyb(make_flyb(spec)).has_value());
}

TEST(Flyb, RejectsTrailingBytesAndTruncation)
{
    TinyFlyb spec;
    spec.trailing_byte = true;
    EXPECT_FALSE(fbt::parse_flyb(make_flyb(spec)).has_value()) << "trailing byte";
    auto bytes = make_flyb({});
    bytes.pop_back();
    EXPECT_FALSE(fbt::parse_flyb(bytes).has_value()) << "truncated buffer";
}

TEST(GraphValidation, RejectsBadTargetsSelfConnectionsSignsAndOrder)
{
    TinyFlyb out_of_range;
    out_of_range.post_idx = {1, 3, 0};
    EXPECT_FALSE(fbt::parse_flyb(make_flyb(out_of_range)).has_value()) << "target past the last neuron";

    TinyFlyb self_connection;
    self_connection.post_idx = {0, 2, 0};
    EXPECT_FALSE(fbt::parse_flyb(make_flyb(self_connection)).has_value()) << "self connection";

    TinyFlyb zero_sign;
    zero_sign.sign = {1, 0, 1};
    EXPECT_FALSE(fbt::parse_flyb(make_flyb(zero_sign)).has_value()) << "zero sign";

    TinyFlyb unsorted;
    unsorted.first_body = 25;
    EXPECT_FALSE(fbt::parse_flyb(make_flyb(unsorted)).has_value()) << "body ids not ascending";

    TinyFlyb decreasing;
    decreasing.row_ptr = {0, 2, 1, 3};
    EXPECT_FALSE(fbt::parse_flyb(make_flyb(decreasing)).has_value()) << "decreasing row offsets";

    TinyFlyb overrun;
    overrun.row_ptr    = {0, 2, 1 << 28, 3};
    const auto overran = fbt::parse_flyb(make_flyb(overrun));
    ASSERT_FALSE(overran.has_value());
    EXPECT_EQ(overran.error(), "row offsets leave the edge list at neuron 1");
}

TEST(RunTimeGraph, ReportsMissingGraphNamesInUtf8)
{
    const std::filesystem::path missing = u8"missing-\u03b1-\U0001f9e0.fbg";
    const auto graph                    = fbt::load_graph_file(missing);
    ASSERT_FALSE(graph.has_value());
    EXPECT_TRUE(graph.error().starts_with("cannot read missing-\xce\xb1-\xf0\x9f\xa7\xa0.fbg: ")) << graph.error();
}

TEST(RunTimeGraph, RoundTripsThroughSerializeAndDeserialize)
{
    const auto graph = fbt::parse_flyb(make_flyb({}));
    ASSERT_TRUE(graph.has_value()) << graph.error();
    const std::vector<std::byte> file = fbt::serialize_graph(*graph);
    EXPECT_GT(file.size(), 16384u) << "sections start past the first 16 KiB page";
    const auto loaded = fbt::deserialize_graph(file);
    ASSERT_TRUE(loaded.has_value()) << loaded.error();
    EXPECT_EQ(loaded->body_id, graph->body_id);
    EXPECT_EQ(loaded->row_ptr, graph->row_ptr);
    EXPECT_EQ(loaded->post_idx, graph->post_idx);
    EXPECT_EQ(loaded->weight, graph->weight);
    EXPECT_EQ(loaded->sign, graph->sign);
    EXPECT_EQ(loaded->type_name(2), "DNp01");
    EXPECT_EQ(loaded->side_name(1), "R");
    EXPECT_NE(loaded->checksum, 0u);
    EXPECT_EQ(loaded->checksum, fbt::deserialize_graph(file)->checksum);
}

TEST(RunTimeGraph, DetectsAFlippedByteInAnySection)
{
    const auto graph = fbt::parse_flyb(make_flyb({}));
    ASSERT_TRUE(graph.has_value()) << graph.error();
    const std::vector<std::byte> file = fbt::serialize_graph(*graph);
    int flipped                       = 0;
    for (std::size_t offset = 16384; offset < file.size(); offset += 16384)
    {
        std::vector<std::byte> damaged = file;
        damaged[offset] ^= std::byte{0x5a};
        ++flipped;
        EXPECT_FALSE(fbt::deserialize_graph(damaged).has_value()) << "damaged section at offset " << offset;
    }

    EXPECT_GT(flipped, 5) << "every section was damaged once";
    std::vector<std::byte> header_damage = file;
    header_damage[70] ^= std::byte{0x01};
    EXPECT_FALSE(fbt::deserialize_graph(header_damage).has_value()) << "damaged section table";
}
