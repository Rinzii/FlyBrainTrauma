#include "graph.hpp"

#include <algorithm>
#include <array>
#include <bit>
#include <cstring>
#include <fstream>
#include <limits>
#include <system_error>

namespace fbt
{
    static_assert(std::endian::native == std::endian::little, "both graph formats are little endian");

    std::uint64_t fnv1a(std::span<const std::byte> bytes, std::uint64_t hash)
    {
        for (std::byte b: bytes)
        {
            hash ^= std::to_integer<std::uint64_t>(b);
            hash *= 0x100000001b3ull;
        }

        return hash;
    }

    namespace
    {
        constexpr std::array<char, 8> graph_magic{'F', 'B', 'T', 'G', 'R', 'A', 'P', 'H'};
        constexpr std::uint32_t graph_version   = 1;
        constexpr std::size_t header_size       = 64;
        constexpr std::size_t entry_size        = 48;
        // 16 KiB pages so either Mac architecture can map a section read-only.
        constexpr std::size_t section_alignment = 16384;
        constexpr std::uint32_t max_sections    = 64;

        enum SectionId : std::uint32_t
        {
            section_body_id        = 1,
            section_sign           = 2,
            section_row_ptr        = 3,
            section_post_idx       = 4,
            section_weight         = 5,
            section_type_idx       = 6,
            section_superclass_idx = 7,
            section_class_idx      = 8,
            section_subclass_idx   = 9,
            section_nt_idx         = 10,
            section_side_idx       = 11,
            section_nerve_idx      = 12,
            section_types          = 20,
            section_superclasses   = 21,
            section_classes        = 22,
            section_subclasses     = 23,
            section_nts            = 24,
            section_sides          = 25,
            section_nerves         = 26,
        };

        // Failure is sticky so a parse checks failed() once after a run of reads.
        class Reader
        {
        public:
            explicit Reader(std::span<const std::byte> bytes) : m_bytes(bytes) {}

            bool failed() const { return m_failed; }
            std::size_t remaining() const { return m_bytes.size() - m_offset; }

            template<typename T>
            T read()
            {
                T value{};
                if (m_failed || remaining() < sizeof(T))
                {
                    fail();
                    return value;
                }

                std::memcpy(&value, m_bytes.data() + m_offset, sizeof(T));
                m_offset += sizeof(T);

                return value;
            }

            template<typename T>
            std::vector<T> read_array(std::size_t count)
            {
                std::vector<T> values;
                if (m_failed || remaining() / sizeof(T) < count)
                {
                    fail();
                    return values;
                }

                values.resize(count);
                std::memcpy(values.data(), m_bytes.data() + m_offset, count * sizeof(T));
                m_offset += count * sizeof(T);

                return values;
            }

            std::string read_string(std::size_t length)
            {
                if (m_failed || remaining() < length)
                {
                    fail();
                    return {};
                }

                std::string text(length, '\0');
                std::memcpy(text.data(), m_bytes.data() + m_offset, length);
                m_offset += length;

                return text;
            }

            void skip(std::size_t count)
            {
                if (m_failed || remaining() < count)
                {
                    fail();
                    return;
                }

                m_offset += count;
            }

        private:
            void fail()
            {
                m_failed = true;
                m_offset = m_bytes.size();
            }

            std::span<const std::byte> m_bytes;
            std::size_t m_offset = 0;
            bool m_failed        = false;
        };

        std::vector<std::string> read_flyb_table(Reader &reader)
        {
            const auto count = reader.read<std::uint16_t>();
            std::vector<std::string> entries;
            entries.reserve(count);
            for (std::uint16_t i = 0; i < count && !reader.failed(); ++i)
            {
                const auto length = reader.read<std::uint16_t>();
                entries.push_back(reader.read_string(length));
            }

            return entries;
        }

        std::expected<std::vector<std::uint32_t>, std::string> to_unsigned(const std::vector<std::int32_t> &values, std::string_view what)
        {
            std::vector<std::uint32_t> converted(values.size());
            for (std::size_t i = 0; i < values.size(); ++i)
            {
                if (values[i] < 0)
                {
                    return std::unexpected(std::string(what) + " has a negative entry at " + std::to_string(i));
                }

                converted[i] = static_cast<std::uint32_t>(values[i]);
            }

            return converted;
        }

        template<typename T>
        std::vector<std::byte> as_bytes(const std::vector<T> &values)
        {
            std::vector<std::byte> bytes(values.size() * sizeof(T));
            if (!bytes.empty())
            {
                std::memcpy(bytes.data(), values.data(), bytes.size());
            }

            return bytes;
        }

        template<typename T>
        void append_value(std::vector<std::byte> &bytes, T value)
        {
            std::array<std::byte, sizeof(T)> buffer{};
            std::memcpy(buffer.data(), &value, sizeof(T));
            bytes.insert(bytes.end(), buffer.begin(), buffer.end());
        }

        std::vector<std::byte> encode_table(const std::vector<std::string> &entries)
        {
            std::vector<std::byte> bytes;
            append_value(bytes, static_cast<std::uint32_t>(entries.size()));
            for (const std::string &entry: entries)
            {
                append_value(bytes, static_cast<std::uint32_t>(entry.size()));
                for (char c: entry)
                {
                    bytes.push_back(static_cast<std::byte>(c));
                }
            }

            return bytes;
        }

        std::expected<std::vector<std::string>, std::string> decode_table(std::span<const std::byte> bytes, std::string_view what)
        {
            Reader reader(bytes);
            const auto count = reader.read<std::uint32_t>();
            if (reader.failed() || count > bytes.size())
            {
                return std::unexpected(std::string(what) + " table has a bad count");
            }

            std::vector<std::string> entries;
            entries.reserve(count);
            for (std::uint32_t i = 0; i < count; ++i)
            {
                const auto length = reader.read<std::uint32_t>();
                entries.push_back(reader.read_string(length));
                if (reader.failed())
                {
                    return std::unexpected(std::string(what) + " table is truncated");
                }
            }

            if (reader.remaining() != 0)
            {
                return std::unexpected(std::string(what) + " table has trailing bytes");
            }

            return entries;
        }

        struct Section
        {
            std::uint32_t id;
            std::uint32_t element_size;
            std::uint64_t element_count;
            std::vector<std::byte> bytes;
        };

        struct Entry
        {
            std::uint32_t id            = 0;
            std::uint32_t element_size  = 0;
            std::uint64_t element_count = 0;
            std::uint64_t offset        = 0;
            std::uint64_t length        = 0;
            std::uint64_t checksum      = 0;
        };

        std::size_t align_up(std::size_t value) { return (value + section_alignment - 1) / section_alignment * section_alignment; }

        template<typename T>
        bool indices_in_range(const std::vector<T> &indices, std::size_t table_size)
        {
            return std::ranges::all_of(indices, [table_size](T index) { return static_cast<std::size_t>(index) < table_size; });
        }
    }

    std::expected<void, std::string> validate_graph(const Graph &graph)
    {
        const std::size_t n = graph.neuron_count;
        const std::size_t e = graph.edge_count;
        if (n == 0)
        {
            return std::unexpected("graph has no neurons");
        }

        const bool sizes_match = graph.body_id.size() == n && graph.sign.size() == n && graph.type_idx.size() == n && graph.superclass_idx.size() == n &&
                                 graph.class_idx.size() == n && graph.subclass_idx.size() == n && graph.nt_idx.size() == n && graph.side_idx.size() == n &&
                                 graph.nerve_idx.size() == n && graph.row_ptr.size() == n + 1 && graph.post_idx.size() == e && graph.weight.size() == e;
        if (!sizes_match)
        {
            return std::unexpected("graph arrays do not match the neuron and edge counts");
        }

        if (graph.row_ptr[0] != 0 || graph.row_ptr[n] != e)
        {
            return std::unexpected("row offsets do not span the edge list");
        }

        for (std::size_t i = 0; i < n; ++i)
        {
            if (graph.row_ptr[i + 1] < graph.row_ptr[i])
            {
                return std::unexpected("row offsets decrease at neuron " + std::to_string(i));
            }

            if (graph.row_ptr[i + 1] > e)
            {
                return std::unexpected("row offsets leave the edge list at neuron " + std::to_string(i));
            }

            for (std::uint32_t k = graph.row_ptr[i]; k < graph.row_ptr[i + 1]; ++k)
            {
                if (graph.post_idx[k] >= n)
                {
                    return std::unexpected("edge " + std::to_string(k) + " targets a neuron past the end");
                }

                if (graph.post_idx[k] == i)
                {
                    return std::unexpected("edge " + std::to_string(k) + " connects neuron " + std::to_string(i) + " to itself");
                }

                if (graph.weight[k] == 0)
                {
                    return std::unexpected("edge " + std::to_string(k) + " has no synapses");
                }
            }

            if (graph.sign[i] != 1 && graph.sign[i] != -1)
            {
                return std::unexpected("neuron " + std::to_string(i) + " has a sign other than plus or minus one");
            }

            if (i > 0 && graph.body_id[i] <= graph.body_id[i - 1])
            {
                return std::unexpected("body ids are not ascending at neuron " + std::to_string(i));
            }
        }

        const bool tables_present = !graph.types.empty() && !graph.superclasses.empty() && !graph.classes.empty() && !graph.subclasses.empty() &&
                                    !graph.nts.empty() && !graph.sides.empty() && !graph.nerves.empty();
        const bool indices_valid  = tables_present && indices_in_range(graph.type_idx, graph.types.size()) &&
                                    indices_in_range(graph.superclass_idx, graph.superclasses.size()) &&
                                    indices_in_range(graph.class_idx, graph.classes.size()) && indices_in_range(graph.subclass_idx, graph.subclasses.size()) &&
                                    indices_in_range(graph.nt_idx, graph.nts.size()) && indices_in_range(graph.side_idx, graph.sides.size()) &&
                                    indices_in_range(graph.nerve_idx, graph.nerves.size());
        if (!indices_valid)
        {
            return std::unexpected("an annotation index is outside its string table");
        }

        return {};
    }

    std::expected<Graph, std::string> parse_flyb(std::span<const std::byte> bytes)
    {
        Reader reader(bytes);
        const std::string magic = reader.read_string(4);
        if (magic != "FLYB")
        {
            return std::unexpected("not a FLYB stream");
        }

        if (reader.read<std::uint32_t>() != 1)
        {
            return std::unexpected("unsupported FLYB version");
        }

        const auto n              = reader.read<std::uint32_t>();
        const auto e              = reader.read<std::uint32_t>();
        const auto retina_count   = reader.read<std::uint32_t>();
        // FLYB stores indices as int32 so every count must fit one.
        constexpr auto signed_max = static_cast<std::uint32_t>(std::numeric_limits<std::int32_t>::max());
        if (n == 0 || n >= signed_max || e >= signed_max || retina_count >= signed_max)
        {
            return std::unexpected("FLYB counts out of range");
        }

        reader.skip(reader.read<std::uint16_t>());
        reader.skip(reader.read<std::uint32_t>());

        Graph graph;
        graph.neuron_count = n;
        graph.edge_count   = e;
        graph.types        = read_flyb_table(reader);
        graph.superclasses = read_flyb_table(reader);
        graph.classes      = read_flyb_table(reader);
        graph.subclasses   = read_flyb_table(reader);
        graph.nts          = read_flyb_table(reader);
        graph.sides        = read_flyb_table(reader);
        read_flyb_table(reader);
        read_flyb_table(reader);
        read_flyb_table(reader);
        graph.nerves = read_flyb_table(reader);

        graph.body_id        = reader.read_array<std::int64_t>(n);

        const auto type_raw  = reader.read_array<std::int32_t>(n);
        graph.superclass_idx = reader.read_array<std::uint8_t>(n);
        graph.class_idx      = reader.read_array<std::uint8_t>(n);
        graph.subclass_idx   = reader.read_array<std::uint16_t>(n);
        graph.nt_idx         = reader.read_array<std::uint8_t>(n);
        graph.sign           = reader.read_array<std::int8_t>(n);
        graph.side_idx       = reader.read_array<std::uint8_t>(n);
        reader.skip(std::size_t{2} * n);
        reader.skip(std::size_t{3} * n);
        graph.nerve_idx = reader.read_array<std::uint8_t>(n);
        reader.skip(std::size_t{12} * n);
        reader.skip(std::size_t{8} * n);

        const auto row_raw  = reader.read_array<std::int32_t>(std::size_t{n} + 1);
        const auto post_raw = reader.read_array<std::int32_t>(e);
        graph.weight        = reader.read_array<std::uint16_t>(e);
        reader.skip(std::size_t{8} * retina_count);
        if (reader.failed())
        {
            return std::unexpected("FLYB stream is truncated");
        }

        if (reader.remaining() != 0)
        {
            return std::unexpected("FLYB stream has " + std::to_string(reader.remaining()) + " trailing bytes");
        }

        auto type_idx = to_unsigned(type_raw, "type index");
        auto row_ptr  = to_unsigned(row_raw, "row offsets");
        auto post_idx = to_unsigned(post_raw, "targets");
        if (!type_idx || !row_ptr || !post_idx)
        {
            return std::unexpected(!type_idx ? type_idx.error() : !row_ptr ? row_ptr.error() : post_idx.error());
        }

        graph.type_idx        = std::move(*type_idx);
        graph.row_ptr         = std::move(*row_ptr);
        graph.post_idx        = std::move(*post_idx);
        graph.source_checksum = fnv1a(bytes);
        if (auto valid = validate_graph(graph); !valid)
        {
            return std::unexpected(valid.error());
        }

        return graph;
    }

    std::vector<std::byte> serialize_graph(const Graph &graph)
    {
        const std::uint64_t n = graph.neuron_count;
        const std::uint64_t e = graph.edge_count;

        std::vector<Section> sections;
        sections.push_back({section_body_id, 8, n, as_bytes(graph.body_id)});
        sections.push_back({section_sign, 1, n, as_bytes(graph.sign)});
        sections.push_back({section_row_ptr, 4, n + 1, as_bytes(graph.row_ptr)});
        sections.push_back({section_post_idx, 4, e, as_bytes(graph.post_idx)});
        sections.push_back({section_weight, 2, e, as_bytes(graph.weight)});
        sections.push_back({section_type_idx, 4, n, as_bytes(graph.type_idx)});
        sections.push_back({section_superclass_idx, 1, n, as_bytes(graph.superclass_idx)});
        sections.push_back({section_class_idx, 1, n, as_bytes(graph.class_idx)});
        sections.push_back({section_subclass_idx, 2, n, as_bytes(graph.subclass_idx)});
        sections.push_back({section_nt_idx, 1, n, as_bytes(graph.nt_idx)});
        sections.push_back({section_side_idx, 1, n, as_bytes(graph.side_idx)});
        sections.push_back({section_nerve_idx, 1, n, as_bytes(graph.nerve_idx)});
        const std::pair<SectionId, const std::vector<std::string> *> tables[] = {
            {section_types, &graph.types},
            {section_superclasses, &graph.superclasses},
            {section_classes, &graph.classes},
            {section_subclasses, &graph.subclasses},
            {section_nts, &graph.nts},
            {section_sides, &graph.sides},
            {section_nerves, &graph.nerves},
        };

        for (const auto &[id, entries]: tables)
        {
            std::vector<std::byte> bytes = encode_table(*entries);
            const std::uint64_t length   = bytes.size();
            sections.push_back({id, 1, length, std::move(bytes)});
        }

        std::vector<std::byte> table;
        std::size_t offset = align_up(header_size + sections.size() * entry_size);
        std::vector<std::size_t> offsets;
        for (const Section &section: sections)
        {
            offsets.push_back(offset);
            append_value(table, section.id);
            append_value(table, section.element_size);
            append_value(table, section.element_count);
            append_value(table, static_cast<std::uint64_t>(offset));
            append_value(table, static_cast<std::uint64_t>(section.bytes.size()));
            append_value(table, fnv1a(section.bytes));
            // Reserved.
            append_value(table, std::uint64_t{0});
            offset = align_up(offset + section.bytes.size());
        }

        std::vector<std::byte> file;
        file.insert(
            file.end(), reinterpret_cast<const std::byte *>(graph_magic.data()), reinterpret_cast<const std::byte *>(graph_magic.data()) + graph_magic.size());
        append_value(file, graph_version);
        append_value(file, static_cast<std::uint32_t>(sections.size()));
        append_value(file, graph.neuron_count);
        append_value(file, graph.edge_count);
        append_value(file, fnv1a(table));
        append_value(file, graph.source_checksum);
        file.resize(header_size);
        file.insert(file.end(), table.begin(), table.end());
        for (std::size_t i = 0; i < sections.size(); ++i)
        {
            file.resize(offsets[i]);
            file.insert(file.end(), sections[i].bytes.begin(), sections[i].bytes.end());
        }

        return file;
    }

    std::expected<Graph, std::string> deserialize_graph(std::span<const std::byte> file)
    {
        if (file.size() < header_size)
        {
            return std::unexpected("graph file is shorter than its header");
        }
        
        Reader header(file.first(header_size));
        const std::string magic = header.read_string(graph_magic.size());
        if (!std::ranges::equal(magic, graph_magic))
        {
            return std::unexpected("not a FlyBrainTrauma graph file");
        }

        if (header.read<std::uint32_t>() != graph_version)
        {
            return std::unexpected("unsupported graph file version");
        }

        const auto section_count = header.read<std::uint32_t>();
        Graph graph;
        graph.neuron_count        = header.read<std::uint32_t>();
        graph.edge_count          = header.read<std::uint32_t>();

        const auto table_checksum = header.read<std::uint64_t>();
        graph.source_checksum     = header.read<std::uint64_t>();
        if (section_count == 0 || section_count > max_sections)
        {
            return std::unexpected("graph file has a bad section count");
        }

        const std::size_t table_end = header_size + std::size_t{section_count} * entry_size;
        if (table_end > file.size())
        {
            return std::unexpected("graph section table is truncated");
        }

        const auto table_bytes = file.subspan(header_size, table_end - header_size);
        if (fnv1a(table_bytes) != table_checksum)
        {
            return std::unexpected("graph section table checksum mismatch");
        }

        std::vector<Entry> entries;
        Reader table(table_bytes);
        for (std::uint32_t i = 0; i < section_count; ++i)
        {
            Entry entry;
            entry.id            = table.read<std::uint32_t>();
            entry.element_size  = table.read<std::uint32_t>();
            entry.element_count = table.read<std::uint64_t>();
            entry.offset        = table.read<std::uint64_t>();
            entry.length        = table.read<std::uint64_t>();
            entry.checksum      = table.read<std::uint64_t>();
            // Reserved.
            table.read<std::uint64_t>();
            entries.push_back(entry);
        }

        std::string failure;
        auto section = [&](std::uint32_t id, std::uint32_t element_size, std::uint64_t element_count, bool count_from_length) -> std::span<const std::byte>
        {
            const auto found = std::ranges::find(entries, id, &Entry::id);
            if (found == entries.end())
            {
                failure = "graph file lacks section " + std::to_string(id);
                return {};
            }

            const Entry &entry        = *found;
            const std::uint64_t count = count_from_length ? entry.length : element_count;
            const bool shape_ok =
                entry.element_size == element_size && entry.element_count == count && count <= file.size() && entry.length == count * element_size;
            const bool place_ok =
                entry.offset % section_alignment == 0 && entry.offset >= table_end && entry.offset <= file.size() && entry.length <= file.size() - entry.offset;
            if (!shape_ok || !place_ok)
            {
                failure = "graph section " + std::to_string(id) + " has a bad shape or position";
                return {};
            }

            const auto bytes = file.subspan(static_cast<std::size_t>(entry.offset), static_cast<std::size_t>(entry.length));
            if (fnv1a(bytes) != entry.checksum)
            {
                failure = "graph section " + std::to_string(id) + " checksum mismatch";
                return {};
            }

            return bytes;
        };

        auto copy_into = [&](auto &target, std::span<const std::byte> bytes)
        {
            using Element = typename std::remove_reference_t<decltype(target)>::value_type;
            target.resize(bytes.size() / sizeof(Element));
            if (!bytes.empty())
            {
                std::memcpy(target.data(), bytes.data(), bytes.size());
            }
        };

        const std::uint64_t n = graph.neuron_count;
        const std::uint64_t e = graph.edge_count;
        copy_into(graph.body_id, section(section_body_id, 8, n, false));
        copy_into(graph.sign, section(section_sign, 1, n, false));
        copy_into(graph.row_ptr, section(section_row_ptr, 4, n + 1, false));
        copy_into(graph.post_idx, section(section_post_idx, 4, e, false));
        copy_into(graph.weight, section(section_weight, 2, e, false));
        copy_into(graph.type_idx, section(section_type_idx, 4, n, false));
        copy_into(graph.superclass_idx, section(section_superclass_idx, 1, n, false));
        copy_into(graph.class_idx, section(section_class_idx, 1, n, false));
        copy_into(graph.subclass_idx, section(section_subclass_idx, 2, n, false));
        copy_into(graph.nt_idx, section(section_nt_idx, 1, n, false));
        copy_into(graph.side_idx, section(section_side_idx, 1, n, false));
        copy_into(graph.nerve_idx, section(section_nerve_idx, 1, n, false));
        const std::pair<SectionId, std::vector<std::string> *> tables[] = {
            {section_types, &graph.types},
            {section_superclasses, &graph.superclasses},
            {section_classes, &graph.classes},
            {section_subclasses, &graph.subclasses},
            {section_nts, &graph.nts},
            {section_sides, &graph.sides},
            {section_nerves, &graph.nerves},
        };

        for (const auto &[id, target]: tables)
        {
            const auto bytes = section(id, 1, 0, true);
            if (!failure.empty())
            {
                break;
            }

            auto decoded = decode_table(bytes, "string");
            if (!decoded)
            {
                return std::unexpected(decoded.error());
            }

            *target = std::move(*decoded);
        }

        if (!failure.empty())
        {
            return std::unexpected(failure);
        }

        // The table holds every section checksum so its hash stands for the whole graph.
        graph.checksum = table_checksum;
        if (auto valid = validate_graph(graph); !valid)
        {
            return std::unexpected(valid.error());
        }

        return graph;
    }

    void settle_signs(Graph &graph)
    {
        for (std::uint32_t i = 0; i < graph.neuron_count; ++i)
        {
            const auto region = graph.class_name(i);
            if (region == "ALLN")
            {
                graph.sign[i] = -1;
            }
            else if (region == "CX" && graph.nt_name(i) == "unclear")
            {
                graph.sign[i] = 0;
            }
        }
    }

    std::string path_utf8(const std::filesystem::path &path)
    {
        const auto utf8 = path.u8string();
        return {reinterpret_cast<const char *>(utf8.data()), utf8.size()};
    }

    std::expected<std::vector<std::byte>, std::string> read_file(const std::filesystem::path &path)
    {
        std::error_code error;
        const auto size = std::filesystem::file_size(path, error);
        if (error)
        {
            return std::unexpected("cannot read " + path_utf8(path) + ": " + error.message());
        }

        std::ifstream stream(path, std::ios::binary);
        std::vector<std::byte> bytes(static_cast<std::size_t>(size));
        if (!stream || !stream.read(reinterpret_cast<char *>(bytes.data()), static_cast<std::streamsize>(size)))
        {
            return std::unexpected("cannot read " + path_utf8(path));
        }

        return bytes;
    }

    std::expected<Graph, std::string> load_graph_file(const std::filesystem::path &path)
    {
        auto bytes = read_file(path);
        if (!bytes)
        {
            return std::unexpected(bytes.error());
        }

        auto graph = deserialize_graph(*bytes);
        if (graph)
        {
            settle_signs(*graph);
        }

        return graph;
    }
}
