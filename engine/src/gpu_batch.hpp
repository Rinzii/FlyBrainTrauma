#pragma once

#include "brain.hpp"
#include "fbt.h"
#include "gpu_layout.hpp"

#include <atomic>
#include <memory>
#include <span>
#include <vector>

namespace fbt::gpu
{
    struct Allocation
    {
        std::shared_ptr<void> memory;
        void *device = memory.get();

        void *get() const { return memory.get(); }
        explicit operator bool() const { return static_cast<bool>(memory); }
    };

    struct Buffer
    {
        Allocation host;
        Allocation device;
    };

    struct Resident
    {
        Allocation storage;
        std::uint32_t active = 0;
        std::uint32_t list   = 0;
    };

    struct Slice
    {
        Brain *brain;
        Resident *resident;
        LoomingObservation observation;
        CrewStimulus stimulus;
        BrainSlice output{};
    };

    struct Transport
    {
        virtual ~Transport()                                                                                                                = default;
        virtual Allocation allocate(std::size_t bytes, bool host)                                                                           = 0;
        virtual void upload(void *target, const void *source, std::size_t bytes)                                                            = 0;
        virtual void download(void *target, const void *source, std::size_t bytes)                                                          = 0;
        virtual void execute(const Circuit *graph, const Buffer &inputs, const Buffer &outputs, const Circuit &layout, fbt_device &reading) = 0;
        virtual std::uint64_t allocated() const                                                                                             = 0;

        virtual std::uint64_t working_set() const { return 0; }
        virtual Buffer exchange(std::size_t bytes) { return {allocate(bytes, true), allocate(bytes, false)}; }
    };

    class Batch
    {
    public:
        Batch(std::unique_ptr<Transport> driver, const Graph &graph, const BrainWiring &wiring);
        void materialize(Brain &brain, const Resident &resident);
        bool advance(std::span<Slice> slices, std::uint32_t steps, fbt_device &reading);
        std::uint64_t bytes() const { return m_driver->allocated(); }
        std::uint64_t working_set() const { return m_driver->working_set(); }

    private:
        void stage(Brain &brain, Resident &resident);
        void reserve(std::size_t size);
        void prepare(Slice &slice, std::uint32_t steps, std::size_t index);
        void finish(Slice &slice, std::uint32_t steps, std::size_t index);
        std::unique_ptr<Transport> m_driver;
        Circuit m_layout{};
        Allocation m_connectome;
        std::vector<std::uint32_t> m_readout;
        std::uint32_t m_pieces = 0;
        Buffer m_inputs;
        Buffer m_outputs;
        std::size_t m_capacity = 0;
    };

    constexpr bool supported_width(std::uint32_t width) { return width == 128 || width == 256 || width == 512 || width == 1024; }

    std::unique_ptr<Transport> open_hip(fbt_device &device, std::atomic<const char *> &stage);
    std::unique_ptr<Transport> open_cuda(fbt_device &device, std::atomic<const char *> &stage);
    std::unique_ptr<Transport> open_metal(fbt_device &device);
    bool hip_available();
    bool cuda_available();
    bool metal_available();
    std::uint32_t supported_backends() noexcept;
    std::unique_ptr<Batch> open(
        const Graph &graph, const BrainWiring &wiring, fbt_device &device, std::uint32_t width, std::atomic<const char *> &stage, bool required = false);
}
