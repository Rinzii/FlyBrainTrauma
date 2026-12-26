#include "fbt_kernel.inc"
#include "hip_api.hpp"

#include <ccmath/ext/clamp.hpp>

#include <algorithm>
#include <array>
#include <chrono>

namespace fbt::gpu
{
    namespace
    {
        using Clock = std::chrono::steady_clock;
        using hip::check;

        class Radeon final : public Transport
        {
        public:
            explicit Radeon(std::atomic<const char *> &stage) : m_stage(stage) {}

            void initialize(fbt_device &device)
            {
                auto &api             = *m_api;
                device.fallback       = FBT_DEVICE_NO_TARGET;
                const auto properties = hip::select(api);

                device.fallback = FBT_DEVICE_MODULE;
                mark("hipModuleLoadData");
                check(api.hipModuleLoadData(&m_module, fbt_kernel));
                mark("hipModuleGetFunction");
                m_width           = device.threads;
                const auto suffix = std::to_string(m_width);
                check(api.hipModuleGetFunction(&m_open, m_module, ("fbt_open_" + suffix).c_str()));
                check(api.hipModuleGetFunction(&m_advance, m_module, ("fbt_advance_" + suffix).c_str()));
                check(api.hipModuleGetFunction(&m_deliver, m_module, ("fbt_deliver_" + suffix).c_str()));
                check(api.hipModuleGetFunction(&m_settle, m_module, ("fbt_settle_" + suffix).c_str()));
                mark("hipStreamCreateWithFlags");
                check(api.hipStreamCreateWithFlags(&m_stream, hipStreamNonBlocking));
                mark("hipEventCreateWithFlags");
                for (auto &event: m_events)
                {
                    check(api.hipEventCreateWithFlags(&event, hipEventBlockingSync));
                }

                device.threads = m_width;
                std::copy_n(properties.name, sizeof(device.name) - 1, device.name);
                device.name[sizeof(device.name) - 1] = 0;
                measure_memory(device);
            }

            ~Radeon() override
            {
                if (m_api->index < 0)
                {
                    return;
                }

                static_cast<void>(m_api->hipSetDevice(m_api->index));
                if (m_stream)
                {
                    static_cast<void>(m_api->hipStreamSynchronize(m_stream));
                    for (auto &plan: m_cache)
                    {
                        if (plan.executable)
                        {
                            static_cast<void>(m_api->hipGraphExecDestroy(plan.executable));
                        }
                    }

                    static_cast<void>(m_api->hipStreamDestroy(m_stream));
                }

                for (auto event: m_events)
                {
                    if (event)
                    {
                        static_cast<void>(m_api->hipEventDestroy(event));
                    }
                }

                if (m_module)
                {
                    static_cast<void>(m_api->hipModuleUnload(m_module));
                }
            }

            std::uint64_t allocated() const override { return m_api->bytes.load(); }

            Allocation allocate(std::size_t bytes, bool host) override
            {
                mark(host ? "hipHostMalloc" : "hipMalloc");
                return hip::allocate(m_api, bytes, host);
            }

            void upload(void *target, const void *source, std::size_t bytes) override
            {
                mark("hipMemcpy upload");
                check(m_api->hipSetDevice(m_api->index));
                check(m_api->hipMemcpy(target, source, bytes, hipMemcpyHostToDevice));
            }

            void download(void *target, const void *source, std::size_t bytes) override
            {
                mark("hipMemcpy download");
                check(m_api->hipSetDevice(m_api->index));
                check(m_api->hipMemcpy(target, source, bytes, hipMemcpyDeviceToHost));
            }

            void execute(const Circuit *graph, const Buffer &inputs, const Buffer &outputs, const Circuit &layout, fbt_device &reading) override
            {
                auto &api = *m_api;
                mark("hipSetDevice");
                check(api.hipSetDevice(api.index));
                auto *in           = inputs.device.get();
                auto *out          = outputs.device.get();
                const auto windows = static_cast<const Job *>(inputs.host.get())->windows;
                const auto n       = static_cast<std::size_t>(reading.batch);
                mark("hipEventRecord before upload");
                check(api.hipEventRecord(m_events[0], m_stream));
                mark("hipMemcpyAsync upload");
                check(api.hipMemcpyAsync(in, inputs.host.get(), n * layout.input_stride, hipMemcpyHostToDevice, m_stream));
                mark("hipEventRecord before kernels");
                check(api.hipEventRecord(m_events[1], m_stream));
                submit({graph, in, out, reading.batch, windows});
                mark("hipEventRecord after kernels");
                check(api.hipEventRecord(m_events[2], m_stream));
                mark("hipMemcpyAsync download");
                check(api.hipMemcpyAsync(outputs.host.get(), out, n * layout.output_stride, hipMemcpyDeviceToHost, m_stream));
                mark("hipEventRecord after download");
                check(api.hipEventRecord(m_events[3], m_stream));

                const auto wait = Clock::now();
                mark(m_capture ? "hipEventSynchronize (graph)" : "hipEventSynchronize (split)");
                check(api.hipEventSynchronize(m_events[3]));
                const auto end  = Clock::now();
                reading.sync_ms = std::chrono::duration<float, std::milli>(end - wait).count();
                mark("hipEventElapsedTime");
                check(api.hipEventElapsedTime(&reading.upload_ms, m_events[0], m_events[1]));
                check(api.hipEventElapsedTime(&reading.kernel_ms, m_events[1], m_events[2]));
                check(api.hipEventElapsedTime(&reading.download_ms, m_events[2], m_events[3]));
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

            struct Launch
            {
                const Circuit *graph;
                void *inputs;
                void *outputs;
                std::uint32_t batch;
                std::uint32_t windows;

                bool operator==(const Launch &) const = default;
            };

            struct Prepared
            {
                Launch launch{};
                hipGraphExec_t executable{};
            };

            void encode(Launch work)
            {
                mark("hipModuleLaunchKernel (split)");
                std::uint32_t window = 0;
                std::array<void *, 4> args{&work.graph, &work.inputs, &work.outputs, &window};
                const auto launch = [&](hipFunction_t kernel, std::uint32_t threads)
                { check(m_api->hipModuleLaunchKernel(kernel, threads / m_width, work.batch, 1, m_width, 1, 1, 0, m_stream, args.data(), nullptr)); };

                launch(m_open, m_width);
                for (; window < work.windows; ++window)
                {
                    launch(m_advance, lanes);
                    launch(m_deliver, lanes);
                }

                launch(m_settle, lanes);
            }

            hipGraphExec_t capture(Launch work)
            {
                auto &api = *m_api;
                mark("hipStreamBeginCapture");
                if (api.hipStreamBeginCapture(m_stream, hipStreamCaptureModeThreadLocal) != hipSuccess)
                {
                    return nullptr;
                }

                hipGraph_t graph{};
                try
                {
                    encode(work);
                }
                catch (...)
                {
                    static_cast<void>(api.hipStreamEndCapture(m_stream, &graph));
                    if (graph)
                    {
                        static_cast<void>(api.hipGraphDestroy(graph));
                    }

                    return nullptr;
                }

                mark("hipStreamEndCapture");
                const auto status = api.hipStreamEndCapture(m_stream, &graph);
                if (!graph)
                {
                    return nullptr;
                }

                mark("hipGraphInstantiate");
                hipGraphExec_t executable{};
                const auto ready = status == hipSuccess && api.hipGraphInstantiate(&executable, graph, nullptr, nullptr, 0) == hipSuccess;
                static_cast<void>(api.hipGraphDestroy(graph));
                return ready ? executable : nullptr;
            }

            void submit(Launch work)
            {
                if (!m_capture)
                {
                    encode(work);
                    return;
                }

                auto entry = std::ranges::find(m_cache, work, &Prepared::launch);
                if (entry == m_cache.end())
                {
                    auto executable = capture(work);
                    if (!executable)
                    {
                        m_capture = false;
                        encode(work);
                        return;
                    }

                    entry = m_cache.begin() + static_cast<std::ptrdiff_t>(m_next++ % m_cache.size());
                    if (entry->executable)
                    {
                        static_cast<void>(m_api->hipGraphExecDestroy(entry->executable));
                    }

                    *entry = {work, executable};
                }

                mark("hipGraphLaunch");
                check(m_api->hipGraphLaunch(entry->executable, m_stream));
            }

            void measure_memory(fbt_device &device) const
            {
                mark("hipMemGetInfo");
                std::size_t available = 0;
                std::size_t total     = 0;
                if (m_api->hipMemGetInfo(&available, &total) == hipSuccess)
                {
                    device.free_bytes  = available;
                    device.total_bytes = total;
                }
            }

            std::atomic<const char *> &m_stage;
            std::shared_ptr<hip::Api> m_api = std::make_shared<hip::Api>();
            hipModule_t m_module{};
            hipFunction_t m_open{};
            hipFunction_t m_advance{};
            hipFunction_t m_deliver{};
            hipFunction_t m_settle{};
            std::array<Prepared, 4> m_cache{};
            std::size_t m_next   = 0;
            std::size_t m_frames = 0;
            bool m_capture       = true;
            hipStream_t m_stream{};
            std::array<hipEvent_t, 4> m_events{};
            unsigned m_width = 0;
            Clock::time_point m_previous{};
        };
    }

    std::unique_ptr<Transport> open_hip(fbt_device &device, std::atomic<const char *> &stage)
    {
        auto driver = std::make_unique<Radeon>(stage);
        driver->initialize(device);
        return driver;
    }

    bool hip_available()
    {
        hip::Api api;
        hip::select(api);

        return api.index >= 0;
    }
}
