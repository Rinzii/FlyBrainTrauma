#pragma once

#include "graph.hpp"

#include <cstddef>
#include <cstdint>
#include <cstring>
#include <initializer_list>
#include <string>
#include <vector>

namespace fbt::test
{
    class FlybWriter
    {
    public:
        void u8(std::uint8_t value) { bytes.push_back(static_cast<std::byte>(value)); }

        template<typename T>
        void raw(T value)
        {
            std::byte buffer[sizeof(T)];
            std::memcpy(buffer, &value, sizeof(T));
            bytes.insert(bytes.end(), buffer, buffer + sizeof(T));
        }

        template<typename T>
        void many(std::initializer_list<T> values)
        {
            for (T value: values)
            {
                raw(value);
            }
        }

        void str16(const std::string &text)
        {
            raw(static_cast<std::uint16_t>(text.size()));
            for (char c: text)
            {
                u8(static_cast<std::uint8_t>(c));
            }
        }

        void str32(const std::string &text)
        {
            raw(static_cast<std::uint32_t>(text.size()));
            for (char c: text)
            {
                u8(static_cast<std::uint8_t>(c));
            }
        }

        void table(const std::vector<std::string> &entries)
        {
            raw(static_cast<std::uint16_t>(entries.size()));
            for (const std::string &entry: entries)
            {
                str16(entry);
            }
        }

        std::vector<std::byte> bytes;
    };

    struct TinyFlyb
    {
        std::vector<std::int32_t> row_ptr{0, 2, 3, 3};
        std::vector<std::int32_t> post_idx{1, 2, 0};
        std::vector<std::uint16_t> weight{5, 60000, 7};
        std::vector<std::int8_t> sign{1, -1, 1};
        std::int64_t first_body      = 10;
        std::uint32_t edges_declared = 3;
        bool trailing_byte           = false;
    };

    inline std::vector<std::byte> make_flyb(const TinyFlyb &spec)
    {
        const std::uint32_t n = 3;
        FlybWriter w;
        w.u8('F');
        w.u8('L');
        w.u8('Y');
        w.u8('B');
        w.raw(std::uint32_t{1});
        w.raw(n);
        w.raw(spec.edges_declared);
        w.raw(std::uint32_t{1});
        w.str16("male-cns:v1.0");
        w.str32("{}");
        w.table({"", "LC4", "DNp01"});
        w.table({"", "visual_projection", "descending_neuron"});
        w.table({"", "visual", "descending"});
        w.table({"", "lobula"});
        w.table({"", "acetylcholine", "gaba"});
        w.table({"", "L", "R"});
        w.table({""});
        w.table({""});
        w.table({""});
        w.table({"", "ADMN"});
        w.many<std::int64_t>({spec.first_body, 20, 30});
        w.many<std::int32_t>({1, 1, 2});
        w.many<std::uint8_t>({1, 1, 2});
        w.many<std::uint8_t>({1, 1, 2});
        w.many<std::uint16_t>({1, 1, 0});
        w.many<std::uint8_t>({1, 2, 1});
        for (std::int8_t s: spec.sign)
        {
            w.raw(s);
        }

        w.many<std::uint8_t>({1, 2, 1});
        w.many<std::int8_t>({-1, -1, -1, -1, -1, -1});
        w.many<std::uint8_t>({0, 0, 0, 0, 0, 0, 0, 0, 0});
        w.many<std::uint8_t>({0, 1, 0});
        for (int i = 0; i < 3 * 3; ++i)
        {
            w.raw(0.0f);
        }

        for (int i = 0; i < 2 * 3; ++i)
        {
            w.raw(std::int32_t{0});
        }

        for (std::int32_t offset: spec.row_ptr)
        {
            w.raw(offset);
        }

        for (std::int32_t target: spec.post_idx)
        {
            w.raw(target);
        }

        for (std::uint16_t count: spec.weight)
        {
            w.raw(count);
        }

        w.raw(std::int32_t{2});
        w.u8(1);
        w.raw(std::int8_t{3});
        w.raw(std::int8_t{4});
        w.u8(0);
        if (spec.trailing_byte)
        {
            w.u8(0);
        }

        return w.bytes;
    }

    inline Graph tiny_graph() { return *parse_flyb(make_flyb({})); }

    inline Graph custom_graph(
        std::uint32_t neuron_count, const std::vector<std::vector<std::pair<std::uint32_t, std::uint16_t>>> &edges, const std::vector<std::int8_t> &signs)
    {
        Graph graph;
        graph.neuron_count = neuron_count;
        graph.row_ptr.push_back(0);
        for (std::uint32_t i = 0; i < neuron_count; ++i)
        {
            graph.body_id.push_back(static_cast<std::int64_t>(i) + 1);
            graph.sign.push_back(signs[i]);
            for (const auto &[target, count]: edges[i])
            {
                graph.post_idx.push_back(target);
                graph.weight.push_back(count);
            }

            graph.row_ptr.push_back(static_cast<std::uint32_t>(graph.post_idx.size()));
        }

        graph.edge_count = static_cast<std::uint32_t>(graph.post_idx.size());
        graph.type_idx.assign(neuron_count, 0);
        graph.superclass_idx.assign(neuron_count, 0);
        graph.class_idx.assign(neuron_count, 0);
        graph.subclass_idx.assign(neuron_count, 0);
        graph.nt_idx.assign(neuron_count, 0);
        graph.side_idx.assign(neuron_count, 0);
        graph.nerve_idx.assign(neuron_count, 0);
        graph.types = graph.superclasses = graph.classes = graph.subclasses = graph.nts = graph.sides = graph.nerves = {""};

        return graph;
    }
}
