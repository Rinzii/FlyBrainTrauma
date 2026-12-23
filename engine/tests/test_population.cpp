#include "population.hpp"
#include "tiny_graph.hpp"

#include <gtest/gtest.h>

#include <cstdint>
#include <string_view>
#include <vector>

namespace
{
    using Ids = std::vector<std::uint32_t>;

    const fbt::Graph &graph()
    {
        static const fbt::Graph tiny = fbt::test::tiny_graph();
        return tiny;
    }

    Ids resolve(std::string_view spec)
    {
        const auto resolved = fbt::resolve_population(graph(), spec);
        EXPECT_TRUE(resolved.has_value()) << spec << ": " << resolved.error();

        return resolved.value_or(Ids{});
    }
}

TEST(Population, ResolvesEverySimpleTerm)
{
    EXPECT_EQ(resolve("LC4"), (Ids{0, 1}));
    EXPECT_EQ(resolve("type:DNp01"), (Ids{2}));
    EXPECT_EQ(resolve("prefix:DN"), (Ids{2}));
    EXPECT_EQ(resolve("contains:C4"), (Ids{0, 1}));
    EXPECT_EQ(resolve("class:visual"), (Ids{0, 1}));
    EXPECT_EQ(resolve("superclass:descending_neuron"), (Ids{2}));
    EXPECT_EQ(resolve("subclass:lobula"), (Ids{0, 1}));
    EXPECT_EQ(resolve("nt:gaba"), (Ids{1}));
    EXPECT_EQ(resolve("nerve:ADMN"), (Ids{1}));
    EXPECT_EQ(resolve("body:20"), (Ids{1}));
    EXPECT_EQ(resolve("body:99"), Ids{}) << "missing body id";
    EXPECT_EQ(resolve("all"), (Ids{0, 1, 2}));
    EXPECT_EQ(resolve("ALL"), (Ids{0, 1, 2})) << "all ignores case";
    EXPECT_EQ(resolve("LC9"), Ids{}) << "unknown type is empty";
}

TEST(Population, AppliesSideSuffixesPerTerm)
{
    EXPECT_EQ(resolve("LC4/R"), (Ids{1}));
    EXPECT_EQ(resolve("LC4/L"), (Ids{0}));
    EXPECT_EQ(resolve("LC4/M"), Ids{});
    EXPECT_EQ(resolve("LC4/R, DNp01"), (Ids{1, 2})) << "suffix on the first term only";
    EXPECT_EQ(resolve("DNp01/L,LC4/R"), (Ids{1, 2})) << "suffix on both terms";
}

TEST(Population, UnionsAndIntersects)
{
    EXPECT_EQ(resolve("DNp01,LC4/L"), (Ids{0, 2})) << "union sorted";
    EXPECT_EQ(resolve("LC4, LC4/R ,"), (Ids{0, 1})) << "union deduplicated and empty terms skipped";
    EXPECT_EQ(resolve("class:visual&nt:gaba"), (Ids{1}));
    EXPECT_EQ(resolve("class:visual & nt:acetylcholine/L"), (Ids{0})) << "intersection with side";
}

TEST(Population, RejectsUnknownTermKindsAndBadBodyIds)
{
    EXPECT_FALSE(fbt::resolve_population(graph(), "color:red").has_value());
    EXPECT_FALSE(fbt::resolve_population(graph(), "body:abc").has_value());
    EXPECT_FALSE(fbt::resolve_population(graph(), "dimorphism:male").has_value()) << "column the run time graph does not carry";
}
