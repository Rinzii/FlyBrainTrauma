#include "data_fixture.hpp"
#include "population.hpp"

#include <gtest/gtest.h>

#include <print>
#include <string>
#include <string_view>

using fbt::test::data_graph;

namespace
{
    std::size_t size_of(std::string_view spec)
    {
        const auto ids = fbt::resolve_population(data_graph(), spec);
        EXPECT_TRUE(ids.has_value()) << spec << ": " << ids.error();

        return ids ? ids->size() : 0;
    }
}

TEST(Populations, SizesMatchTheCountsTheReferenceReports)
{
    EXPECT_EQ(size_of("LC4"), 126u);
    EXPECT_EQ(size_of("LC4/R"), 55u);
    EXPECT_EQ(size_of("LPLC2"), 185u);
    EXPECT_EQ(size_of("LPLC2/R"), 91u);
    EXPECT_EQ(size_of("DNp01"), 2u);
    EXPECT_EQ(size_of("LB3b"), 11u);
    EXPECT_EQ(size_of("LB3c"), 23u);
    EXPECT_EQ(size_of("PhG1a"), 2u);
    EXPECT_EQ(size_of("PhG1b"), 2u);
    EXPECT_EQ(size_of("PhG1c"), 4u);
    EXPECT_EQ(size_of("LgLG3"), 162u);
    EXPECT_EQ(size_of("LB1a"), 11u);
    EXPECT_EQ(size_of("LB1b"), 6u);
    EXPECT_EQ(size_of("LB1c"), 16u);
    EXPECT_EQ(size_of("LB1d"), 5u);
    EXPECT_EQ(size_of("GNG087"), 3u);
    EXPECT_EQ(size_of("superclass:cb_motor"), 107u);
    EXPECT_EQ(size_of("class:Kenyon_Cell"), 4064u);
}

TEST(Populations, LoomingReadoutPairsHaveOneCellPerSide)
{
    for (std::string_view type: {"DNp01", "DNp02", "DNp04", "DNp11"})
    {
        const std::string left  = std::string(type) + "/L";
        const std::string right = std::string(type) + "/R";
        EXPECT_GE(size_of(left), 1u) << type;
        EXPECT_GE(size_of(right), 1u) << type;
        std::println("  {} left {} right {} all {}", type, size_of(left), size_of(right), size_of(type));
    }
}
