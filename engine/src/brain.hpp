#pragma once

#include "decoder.hpp"
#include "graph.hpp"
#include "looming.hpp"
#include "network.hpp"

#include <array>
#include <cstdint>
#include <expected>
#include <string>
#include <vector>

namespace fbt
{
    namespace gpu
    {
        class Batch;
    }

    struct BrainWiring
    {
        std::array<std::vector<std::uint32_t>, 2> lc4;
        std::array<std::vector<std::uint32_t>, 2> lplc2;
        std::vector<std::uint32_t> giant_fiber;
        std::array<std::vector<std::uint32_t>, 2> turn;
        std::array<std::vector<std::uint32_t>, 2> lc10d{};
        std::array<std::vector<std::uint32_t>, 2> dna02{};
        std::array<std::vector<std::uint32_t>, 3> sugar{};
        std::vector<std::uint32_t> mn9{};
        std::shared_ptr<const MushroomBody> mushroom{};
    };

    std::expected<BrainWiring, std::string> looming_wiring(const Graph &graph);
    std::uint64_t motor_map_hash();

    struct LoomingObservation
    {
        double size_deg            = 0.0;
        double expansion_deg_per_s = 0.0;
        double bearing_deg         = 0.0;
        double contrast            = 0.0;
    };

    struct CrewStimulus
    {
        double left  = 0.0;
        double right = 0.0;
        bool contact = false;
        Experience experience{};
    };

    struct BrainSlice
    {
        LoomingDrive drive;
        std::uint32_t giant_fiber_spikes = 0;
        std::uint32_t turn_left_spikes   = 0;
        std::uint32_t turn_right_spikes  = 0;
        float thrust                     = 0.0f;
        float turn                       = 0.0f;
        float approach                   = 0.0f;
        float act_hz                     = 0.0f;
    };

    class Brain
    {
    public:
        Brain(const Graph &graph, std::uint64_t seed, BrainWiring wiring);

        BrainSlice advance(const LoomingObservation &observation, std::uint32_t steps, CrewStimulus crew = {});
        void set_muted(bool muted) { m_decoder.set_muted(muted); }
        const Network &network() const { return m_network; }
        Memory &memory() { return m_memory; }
        const Memory &memory() const { return m_memory; }

    private:
        friend class Checkpoint;
        friend class gpu::Batch;
        std::span<const Pulse> prepare(BrainSlice &slice, const LoomingObservation &observation, const CrewStimulus &crew);
        BrainSlice finish(BrainSlice slice, const Experience &experience, std::uint32_t steps);
        BrainWiring m_wiring;
        Network m_network;
        Decoder m_decoder;
        Memory m_memory;
    };
}
