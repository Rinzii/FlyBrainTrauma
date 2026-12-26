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
        std::array<std::vector<std::uint32_t>, 2> lc4; // How rapidly an approaching object appears to grow.
        std::array<std::vector<std::uint32_t>, 2> lplc2; // How large that object appears.
        std::vector<std::uint32_t> giant_fiber; // A spike can trigger an escape.
        std::array<std::vector<std::uint32_t>, 2> turn; // We turn away from the more active side.

        std::array<std::vector<std::uint32_t>, 2> lc10d{}; // How strongly each target draws attention.
        std::array<std::vector<std::uint32_t>, 2> dna02{}; // Biases the choice between the two offers.
        std::array<std::vector<std::uint32_t>, 3> sugar{}; // Sugar receptors repurposed to signal contact.
        std::vector<std::uint32_t> mn9{}; // When to start or continue an interaction.

        std::shared_ptr<const MushroomBody> mushroom{}; // Shared wiring for associative learning.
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
        std::uint32_t spikes             = 0;
        std::uint32_t flags              = 0;
        bool cleared                     = false;
    };

    class Brain
    {
    public:
        Brain(const Graph &graph, std::uint64_t seed, BrainWiring wiring);

        BrainSlice advance(const LoomingObservation &observation, std::uint32_t steps, CrewStimulus crew = {});
        void set_muted(bool muted) { m_decoder.set_muted(muted); }
        void rouse() { m_roused = true; }
        const Network &network() const { return m_network; }
        Memory &memory() { return m_memory; }
        const Memory &memory() const { return m_memory; }

    private:
        friend class Checkpoint;
        friend class gpu::Batch;
        static constexpr std::uint32_t sustained = model::steps_per_second;
        static constexpr std::uint32_t strained  = 2 * model::steps_per_second;
        static constexpr std::uint32_t rest      = model::steps_per_second / 4;
        static constexpr std::uint32_t ramp      = model::steps_per_second;

        std::span<const Pulse> prepare(BrainSlice &slice, const LoomingObservation &observation, const CrewStimulus &crew, std::uint32_t steps);
        BrainSlice finish(BrainSlice slice, const Experience &experience, std::uint32_t steps);
        void expect(double response_hz, std::uint32_t steps);
        void regulate(BrainSlice &slice, std::uint32_t steps);
        void discharge(BrainSlice &slice);
        BrainWiring m_wiring;
        Network m_network;
        Decoder m_decoder;
        Memory m_memory;
        std::uint64_t m_spikes_before  = 0;
        double m_response_hz           = 0.0;
        double m_hum_hz                = 0.0;
        std::uint32_t m_high_steps     = 0;
        std::uint32_t m_rest_remaining = 0;
        std::uint32_t m_ramp_remaining = 0;
        std::uint32_t m_exposure       = 0;
        bool m_roused                  = false;
    };
}
