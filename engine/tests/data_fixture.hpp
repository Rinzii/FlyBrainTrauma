#pragma once

#include "graph.hpp"

#include <gtest/gtest.h>

#include <filesystem>
#include <optional>

namespace fbt::test
{
    inline std::filesystem::path &data_graph_path()
    {
        static std::filesystem::path path;
        return path;
    }

    inline std::optional<Graph> &data_graph_slot()
    {
        static std::optional<Graph> graph;
        return graph;
    }

    inline const Graph &data_graph() { return *data_graph_slot(); }

    inline const Graph &raw_graph()
    {
        static const Graph graph = *deserialize_graph(*read_file(data_graph_path()));
        return graph;
    }

    class DataGraphEnvironment : public testing::Environment
    {
    public:
        void SetUp() override
        {
            ASSERT_FALSE(data_graph_path().empty()) << "usage: fbt_data_tests [gtest flags] <graph.fbg>";
            auto loaded = load_graph_file(data_graph_path());
            ASSERT_TRUE(loaded.has_value()) << "cannot load " << data_graph_path() << ": " << loaded.error();
            data_graph_slot() = std::move(*loaded);
        }
    };
}
