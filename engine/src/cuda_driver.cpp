#include "cuda_api.hpp"
#include "fbt_cuda.inc"

#include <ccmath/ext/clamp.hpp>

#include <array>
#include <chrono>

namespace fbt::gpu
{
    namespace
    {
        using Clock = std::chrono::steady_clock;
        using cuda::check;

        class Nvidia final : public Transport
        {
        public:
            explicit Nvidia(std::atomic<const char *> &stage) : m_stage(stage) {}

            void initialize(fbt_device &device)
            {
                auto &api       = *m_api;
                device.fallback = FBT_DEVICE_NO_TARGET;
                mark("cuDevicePrimaryCtxRetain");
                cuda::connect(api);

                device.fallback = FBT_DEVICE_MODULE;
                mark("cuModuleLoadData");
                check(api.cuModuleLoadData(&m_module, fbt_kernel));
                mark("cuModuleGetFunction");
                check(api.cuModuleGetFunction(&m_open, m_module, "fbt_open"));
                check(api.cuModuleGetFunction(&m_advance, m_module, "fbt_advance"));
                check(api.cuModuleGetFunction(&m_deliver, m_module, "fbt_deliver"));
                check(api.cuModuleGetFunction(&m_settle, m_module, "fbt_settle"));
                mark("cuStreamCreate");
                check(api.cuStreamCreate(&m_stream, cuda::stream_non_blocking));
                mark("cuEventCreate");
                for (auto &event: m_events)
                {
                    check(api.cuEventCreate(&event, cuda::event_blocks));
                }

                mark("cuDeviceGetName");
                check(api.cuDeviceGetName(device.name, sizeof(device.name), api.device));
                m_width = device.threads;
                measure_memory(device);
            }

            ~Nvidia() override
            {
                if (!m_api->context)
                {
                    return;
                }

                static_cast<void>(m_api->cuCtxSetCurrent(m_api->context));
                if (m_stream)
                {
                    static_cast<void>(m_api->cuStreamSynchronize(m_stream));
                    static_cast<void>(m_api->cuStreamDestroy_v2(m_stream));
                }

                for (auto event: m_events)
                {
                    if (event)
                    {
                        static_cast<void>(m_api->cuEventDestroy_v2(event));
                    }
                }

                if (m_module)
                {
                    static_cast<void>(m_api->cuModuleUnload(m_module));
                }
            }

            std::uint64_t allocated() const override { return m_api->bytes.load(); }

            Allocation allocate(std::size_t bytes, bool host) override
            {
                mark(host ? "cuMemHostAlloc" : "cuMemAlloc");
                return cuda::allocate(m_api, bytes, host);
            }

            void upload(void *target, const void *source, std::size_t bytes) override
            {
                mark("cuMemcpyHtoDAsync resident");
                check(m_api->cuCtxSetCurrent(m_api->context));
                check(m_api->cuMemcpyHtoDAsync_v2(std::bit_cast<cuda::Address>(target), source, bytes, m_stream));
                check(m_api->cuStreamSynchronize(m_stream));
            }

            void download(void *target, const void *source, std::size_t bytes) override
            {
                mark("cuMemcpyDtoHAsync resident");
                check(m_api->cuCtxSetCurrent(m_api->context));
                check(m_api->cuMemcpyDtoHAsync_v2(target, std::bit_cast<cuda::Address>(source), bytes, m_stream));
                check(m_api->cuStreamSynchronize(m_stream));
            }

            void execute(const Circuit *graph, const Buffer &inputs, const Buffer &outputs, const Circuit &layout, fbt_device &reading) override
            {
                auto &api = *m_api;
                mark("cuCtxSetCurrent");
                check(api.cuCtxSetCurrent(api.context));
                auto *in           = inputs.device.get();
                auto *out          = outputs.device.get();
                const auto windows = static_cast<const Job *>(inputs.host.get())->windows;
                const auto n       = static_cast<std::size_t>(reading.batch);
                mark("cuEventRecord before upload");
                check(api.cuEventRecord(m_events[0], m_stream));
                mark("cuMemcpyHtoDAsync upload");
                check(api.cuMemcpyHtoDAsync_v2(std::bit_cast<cuda::Address>(in), inputs.host.get(), n * layout.input_stride, m_stream));
                mark("cuEventRecord before kernels");
                check(api.cuEventRecord(m_events[1], m_stream));
                launch(graph, in, out, reading.batch, windows);
                mark("cuEventRecord after kernels");
                check(api.cuEventRecord(m_events[2], m_stream));
                mark("cuMemcpyDtoHAsync download");
                check(api.cuMemcpyDtoHAsync_v2(outputs.host.get(), std::bit_cast<cuda::Address>(out), n * layout.output_stride, m_stream));
                mark("cuEventRecord after download");
                check(api.cuEventRecord(m_events[3], m_stream));

                const auto wait = Clock::now();
                mark("cuEventSynchronize");
                check(api.cuEventSynchronize(m_events[3]));
                const auto end  = Clock::now();
                reading.sync_ms = std::chrono::duration<float, std::milli>(end - wait).count();
                mark("cuEventElapsedTime");
                check(api.cuEventElapsedTime(&reading.upload_ms, m_events[0], m_events[1]));
                check(api.cuEventElapsedTime(&reading.kernel_ms, m_events[1], m_events[2]));
                check(api.cuEventElapsedTime(&reading.download_ms, m_events[2], m_events[3]));
                const auto wall = std::chrono::duration<float, std::milli>(end - m_previous).count();
                reading.busy    = reading.dispatches && wall > 0 ? ccm::ext::clamp(reading.kernel_ms / wall, 0.0f, 1.0f) : -1.0f;
                m_previous      = end;
                reading.dispatches += 2 + 2 * windows;
                if (m_frames++ % 60 == 0)
                {
                    measure_memory(reading);
                }

                mark("checking GPU output");
            }

        private:
            void mark(const char *stage) const { m_stage.store(stage, std::memory_order_relaxed); }

            void launch(const Circuit *graph, void *inputs, void *outputs, std::uint32_t brains, std::uint32_t windows)
            {
                mark("cuLaunchKernel");
                std::uint32_t window = 0;
                std::array<void *, 4> args{&graph, &inputs, &outputs, &window};
                const auto dispatch = [&](cuda::Function kernel, std::uint32_t threads)
                { check(m_api->cuLaunchKernel(kernel, threads / m_width, brains, 1, m_width, 1, 1, 0, m_stream, args.data(), nullptr)); };

                dispatch(m_open, m_width);
                for (; window < windows; ++window)
                {
                    dispatch(m_advance, lanes);
                    dispatch(m_deliver, lanes);
                }

                dispatch(m_settle, lanes);
            }

            void measure_memory(fbt_device &device) const
            {
                mark("cuMemGetInfo");
                std::size_t available = 0;
                std::size_t total     = 0;
                if (m_api->cuMemGetInfo_v2(&available, &total) == cuda::success)
                {
                    device.free_bytes  = available;
                    device.total_bytes = total;
                }
            }

            std::atomic<const char *> &m_stage;
            std::shared_ptr<cuda::Api> m_api = std::make_shared<cuda::Api>();
            cuda::Program m_module{};
            cuda::Function m_open{};
            cuda::Function m_advance{};
            cuda::Function m_deliver{};
            cuda::Function m_settle{};
            cuda::Stream m_stream{};
            std::array<cuda::Event, 4> m_events{};
            std::size_t m_frames = 0;
            unsigned m_width     = 0;
            Clock::time_point m_previous{};
        };
    }

    std::unique_ptr<Transport> open_cuda(fbt_device &device, std::atomic<const char *> &stage)
    {
        auto driver = std::make_unique<Nvidia>(stage);
        driver->initialize(device);

        return driver;
    }

    bool cuda_available()
    {
        cuda::Api api;
        cuda::select(api);

        return true;
    }
}
