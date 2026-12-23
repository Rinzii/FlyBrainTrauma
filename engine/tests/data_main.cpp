#include "data_fixture.hpp"

#include <gtest/gtest.h>

int main(int argc, char **argv)
{
    testing::InitGoogleTest(&argc, argv);
    if (argc > 1)
    {
        fbt::test::data_graph_path() = argv[1];
    }

    testing::AddGlobalTestEnvironment(new fbt::test::DataGraphEnvironment);

    return RUN_ALL_TESTS();
}
