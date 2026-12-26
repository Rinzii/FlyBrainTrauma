#pragma once

#include "graph.hpp"
#include "neuron.hpp"

#include <array>
#include <cstdint>
#include <memory>
#include <span>
#include <vector>

namespace fbt
{
    class Checkpoint;

    struct Experience
    {
        std::array<std::uint32_t, 2> cue{};
        std::uint32_t reward     = 0;
        std::uint32_t punishment = 0;
        bool learn               = true;
    };

    struct Kenyon
    {
        std::uint32_t neuron;
        std::array<std::uint32_t, 2> edge;
    };

    struct MushroomBody
    {
        static constexpr std::size_t categories = 16;
        static constexpr std::size_t pattern    = 30;
        static constexpr std::size_t common     = 21;
        std::vector<Kenyon> cells;
        std::vector<std::uint32_t> index;
        std::array<std::array<std::uint32_t, 2>, 2> output{};
        std::array<std::vector<std::uint32_t>, 2> dopamine;
        std::array<std::vector<std::uint32_t>, 2> projection;
    };

    std::shared_ptr<const MushroomBody> mushroom_body(const Graph &graph);

    struct Synapse
    {
        float labile = 0;
        float stable = 0;
        float tag    = 0;
        float primed = 0;
    };

    struct Trace
    {
        float eligibility = 0;
        float fatigue     = 0;
        std::array<Synapse, 2> synapse{};
    };

    struct MemoryReading
    {
        std::array<float, 2> dopamine{};
        std::array<float, 2> valence{};
        std::array<std::uint32_t, 2> output_spikes{};
        std::uint32_t kenyon_spikes = 0;
        std::uint32_t modified      = 0;
        float labile                = 0;
        float stable                = 0;
        float fatigue               = 0;
        float consolidated          = 0;
        float forgotten             = 0;
        std::uint64_t pairings      = 0;
    };

    class Memory
    {
    public:
        explicit Memory(std::shared_ptr<const MushroomBody> circuit);
        std::span<const Pulse> present(const Experience &input, std::uint64_t step);
        float update(std::span<const std::uint32_t> spikes, const Experience &input, std::uint32_t steps);
        const MemoryReading &reading() const { return m_reading; }
        const MushroomBody *circuit() const { return m_circuit.get(); }
        const std::vector<Trace> &traces() const { return m_traces; }
        std::int32_t gain_units(std::size_t cell, std::size_t channel) const
        {
            return static_cast<std::int32_t>(m_gains[cell][channel] * whole_synapse + 0.5f);
        }
        bool engaged() const { return m_engaged; }

    private:
        friend class Checkpoint;
        std::array<std::uint32_t, MushroomBody::pattern> assembly(std::size_t side, std::uint32_t cue) const;
        float learned(std::size_t side) const;

        std::shared_ptr<const MushroomBody> m_circuit;
        std::vector<Trace> m_traces;
        std::vector<std::array<float, 2>> m_gains;
        std::vector<Pulse> m_pulses;
        std::vector<std::uint8_t> m_presented;
        std::array<std::uint32_t, 2> m_cue{};
        std::array<std::uint64_t, 2> m_next{};
        MemoryReading m_reading{};
        bool m_engaged = false;
    };
}
