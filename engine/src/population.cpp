#include "population.hpp"

#include <algorithm>
#include <charconv>
#include <functional>

namespace fbt
{
    namespace
    {
        bool is_space(char c) { return c == ' ' || c == '\t' || c == '\r' || c == '\n'; }

        std::string_view trim(std::string_view text)
        {
            while (!text.empty() && is_space(text.front()))
            {
                text.remove_prefix(1);
            }

            while (!text.empty() && is_space(text.back()))
            {
                text.remove_suffix(1);
            }

            return text;
        }

        char lower(char c) { return c >= 'A' && c <= 'Z' ? static_cast<char>(c - 'A' + 'a') : c; }

        bool equals_ignoring_case(std::string_view a, std::string_view b)
        {
            return a.size() == b.size() && std::ranges::equal(a, b, [](char x, char y) { return lower(x) == lower(y); });
        }

        std::vector<std::string_view> split(std::string_view text, char separator)
        {
            std::vector<std::string_view> parts;
            std::size_t start = 0;
            for (std::size_t i = 0; i <= text.size(); ++i)
            {
                if (i == text.size() || text[i] == separator)
                {
                    parts.push_back(text.substr(start, i - start));
                    start = i + 1;
                }
            }
            
            return parts;
        }

        std::vector<std::uint32_t> select(const Graph &graph, const std::function<bool(std::uint32_t)> &keep)
        {
            std::vector<std::uint32_t> ids;
            for (std::uint32_t i = 0; i < graph.neuron_count; ++i)
            {
                if (keep(i))
                {
                    ids.push_back(i);
                }
            }

            return ids;
        }

        std::expected<std::vector<std::uint32_t>, std::string> simple_term(const Graph &graph, std::string_view term)
        {
            const std::size_t colon = term.find(':');
            if (colon == std::string_view::npos)
            {
                if (equals_ignoring_case(term, "all"))
                {
                    return select(graph, [](std::uint32_t) { return true; });
                }
                
                return select(graph, [&](std::uint32_t i) { return graph.type_name(i) == term; });
            }

            std::string kind(trim(term.substr(0, colon)));
            std::ranges::transform(kind, kind.begin(), lower);
            const std::string_view arg = trim(term.substr(colon + 1));
            if (kind == "prefix")
            {
                return select(graph, [&](std::uint32_t i) { return graph.type_name(i).starts_with(arg); });
            }

            if (kind == "contains")
            {
                return select(graph, [&](std::uint32_t i) { return graph.type_name(i).find(arg) != std::string_view::npos; });
            }

            if (kind == "type")
            {
                return select(graph, [&](std::uint32_t i) { return graph.type_name(i) == arg; });
            }

            if (kind == "class")
            {
                return select(graph, [&](std::uint32_t i) { return graph.class_name(i) == arg; });
            }

            if (kind == "superclass")
            {
                return select(graph, [&](std::uint32_t i) { return graph.superclass_name(i) == arg; });
            }

            if (kind == "subclass")
            {
                return select(graph, [&](std::uint32_t i) { return graph.subclass_name(i) == arg; });
            }

            if (kind == "nt")
            {
                return select(graph, [&](std::uint32_t i) { return graph.nt_name(i) == arg; });
            }

            if (kind == "nerve")
            {
                return select(graph, [&](std::uint32_t i) { return graph.nerve_name(i) == arg; });
            }

            if (kind == "all")
            {
                return select(graph, [](std::uint32_t) { return true; });
            }

            if (kind == "body")
            {
                std::int64_t body       = 0;
                const auto [end, error] = std::from_chars(arg.data(), arg.data() + arg.size(), body);
                if (error != std::errc{} || end != arg.data() + arg.size())
                {
                    return std::unexpected("body id is not a number: " + std::string(arg));
                }

                const auto found = std::ranges::lower_bound(graph.body_id, body);
                if (found == graph.body_id.end() || *found != body)
                {
                    return std::vector<std::uint32_t>{};
                }

                return std::vector<std::uint32_t>{static_cast<std::uint32_t>(found - graph.body_id.begin())};
            }

            if (kind == "dimorphism" || kind == "frudsx" || kind == "neuromere")
            {
                return std::unexpected("the run time graph does not carry the " + kind + " column");
            }

            return std::unexpected("unknown population term: " + std::string(term));
        }

        std::expected<std::vector<std::uint32_t>, std::string> term_ids(const Graph &graph, std::string_view term)
        {
            // Parts joined by & intersect. Commas in the spec union.
            if (term.find('&') == std::string_view::npos)
            {
                return simple_term(graph, term);
            }

            std::vector<std::uint32_t> accumulated;
            bool first = true;
            for (std::string_view part: split(term, '&'))
            {
                auto ids = simple_term(graph, trim(part));
                if (!ids)
                {
                    return ids;
                }

                if (first)
                {
                    accumulated = std::move(*ids);
                    first       = false;
                    continue;
                }

                std::vector<std::uint32_t> kept;
                std::ranges::sort(*ids);
                for (std::uint32_t id: accumulated)
                {
                    if (std::ranges::binary_search(*ids, id))
                    {
                        kept.push_back(id);
                    }
                }

                accumulated = std::move(kept);
            }

            return accumulated;
        }
    }

    std::expected<std::vector<std::uint32_t>, std::string> resolve_population(const Graph &graph, std::string_view spec)
    {
        std::vector<std::uint32_t> all_ids;
        for (std::string_view raw: split(spec, ','))
        {
            std::string_view term = trim(raw);
            if (term.empty())
            {
                continue;
            }

            // A trailing /X names a side. A slash anywhere else belongs to the type name.
            std::string_view side;
            const std::size_t slash = term.rfind('/');
            if (slash != std::string_view::npos && slash > 0 && slash == term.size() - 2)
            {
                side = term.substr(slash + 1);
                term = term.substr(0, slash);
            }

            auto ids = term_ids(graph, term);
            if (!ids)
            {
                return ids;
            }

            for (std::uint32_t id: *ids)
            {
                if (side.empty() || graph.side_name(id) == side)
                {
                    all_ids.push_back(id);
                }
            }
        }

        std::ranges::sort(all_ids);
        const auto [first_duplicate, end] = std::ranges::unique(all_ids);
        all_ids.erase(first_duplicate, end);

        return all_ids;
    }
}
