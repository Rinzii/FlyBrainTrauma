#include "gpu_batch.hpp"

#define NS_PRIVATE_IMPLEMENTATION
#define MTL_PRIVATE_IMPLEMENTATION
#define CA_PRIVATE_IMPLEMENTATION
#include <ccmath/ext/clamp.hpp>

#include <Foundation/Foundation.hpp>
#include <Metal/Metal.hpp>
#include <QuartzCore/QuartzCore.hpp>

#include <algorithm>
#include <atomic>
#include <bit>
#include <chrono>
#include <cstdlib>
#include <cstring>
#include <mutex>
#include <numeric>
#include <semaphore>
#include <stdexcept>
#include <string>

#include "fbt_metal.inc"

namespace fbt::gpu
{
    namespace
    {
        using Clock = std::chrono::steady_clock;

        template<class T>
        NS::SharedPtr<T> take(T *object)
        {
            if (!object)
            {
                throw std::runtime_error("Could not create a Metal 4 resource");
            }

            return NS::TransferPtr(object);
        }

        NS::SharedPtr<MTL::ComputePipelineState> make_pipeline(MTL::Library *library, MTL4::Compiler *compiler, unsigned width, const std::string &symbol)
        {
            NS::Error *error = nullptr;
            auto function = take(MTL4::LibraryFunctionDescriptor::alloc()->init());
            function->setName(NS::String::string(symbol.c_str(), NS::UTF8StringEncoding));
            function->setLibrary(library);

            auto descriptor = take(MTL4::ComputePipelineDescriptor::alloc()->init());
            descriptor->setComputeFunctionDescriptor(function.get());
            descriptor->setMaxTotalThreadsPerThreadgroup(width);
            descriptor->setRequiredThreadsPerThreadgroup(MTL::Size{width, 1, 1});
            auto pipeline         = take(compiler->newComputePipelineState(descriptor.get(), nullptr, &error));

            if (pipeline->threadExecutionWidth() != 32 || pipeline->maxTotalThreadsPerThreadgroup() < width)
            {
                throw std::runtime_error("Incompatible Metal SIMD group");
            }

            return pipeline;
        }

        struct Resources
        {
            std::mutex guard;
            NS::SharedPtr<MTL::ResidencySet> set;
            std::atomic<std::uint64_t> bytes = 0;
        };

        class Metal final : public Transport
        {
        public:
            explicit Metal(fbt_device &reading)
            {
                reading.fallback = FBT_DEVICE_NO_TARGET;
                m_device         = take(MTL::CreateSystemDefaultDevice());

                if (!m_device->supportsFamily(MTL::GPUFamilyMetal4))
                {
                    throw std::runtime_error("Metal 4 is unavailable");
                }

                reading.fallback = FBT_DEVICE_MODULE;
                m_width          = reading.threads;
                auto image       = dispatch_data_create(fbt_kernel, sizeof(fbt_kernel), nullptr, DISPATCH_DATA_DESTRUCTOR_DEFAULT);
                NS::Error *error = nullptr;
                auto library     = NS::TransferPtr(m_device->newLibrary(image, &error));
                dispatch_release(image);

                if (!library)
                {
                    throw std::runtime_error("Could not load the Metal 4 kernel");
                }

                auto compiler_options = take(MTL4::CompilerDescriptor::alloc()->init());
                auto compiler         = take(m_device->newCompiler(compiler_options.get(), &error));

                m_open    = make_pipeline(library.get(), compiler.get(), m_width, "fbt_open");
                m_advance = make_pipeline(library.get(), compiler.get(), m_width, "fbt_advance");
                m_deliver = make_pipeline(library.get(), compiler.get(), m_width, "fbt_deliver");
                m_settle  = make_pipeline(library.get(), compiler.get(), m_width, "fbt_settle");

                auto bindings    = take(MTL4::ArgumentTableDescriptor::alloc()->init());
                bindings->setMaxBufferBindCount(4);
                m_arguments = take(m_device->newArgumentTable(bindings.get(), &error));

                m_queue          = take(m_device->newMTL4CommandQueue());
                m_allocator      = take(m_device->newCommandAllocator());
                m_command        = take(m_device->newCommandBuffer());
                auto residency   = take(MTL::ResidencySetDescriptor::alloc()->init());
                m_resources->set = take(m_device->newResidencySet(residency.get(), &error));
                m_queue->addResidencySet(m_resources->set.get());

                m_windows = allocate(FBT_MAX_STEPS_PER_FRAME / window_steps * sizeof(std::uint32_t), false);
                std::iota(windows(), windows() + FBT_MAX_STEPS_PER_FRAME / window_steps, 0u);

                reading.threads = m_width;
                std::strncpy(reading.name, m_device->name()->utf8String(), sizeof(reading.name) - 1);
            }

            std::uint64_t allocated() const override { return m_resources->bytes.load(); }
            std::uint64_t working_set() const override { return m_device->recommendedMaxWorkingSetSize(); }

            Allocation allocate(std::size_t bytes, bool) override
            {
                auto pool   = take(NS::AutoreleasePool::alloc()->init());
                auto buffer = NS::TransferPtr(m_device->newBuffer(bytes, MTL::ResourceStorageModeShared));

                if (!buffer)
                {
                    throw std::bad_alloc();
                }

                {
                    std::lock_guard lock(m_resources->guard);
                    m_resources->set->addAllocation(buffer.get());
                }

                m_resources->bytes.fetch_add(buffer->allocatedSize());
                auto release = [resources = m_resources, buffer](void *)
                {
                    std::lock_guard lock(resources->guard);
                    resources->set->removeAllocation(buffer.get());
                    resources->set->commit();
                    resources->bytes.fetch_sub(buffer->allocatedSize());
                };

                return {{buffer->contents(), std::move(release)}, std::bit_cast<void *>(buffer->gpuAddress())};
            }

            Buffer exchange(std::size_t bytes) override
            {
                auto shared = allocate(bytes, false);
                return {shared, shared};
            }

            void upload(void *to, const void *from, std::size_t bytes) override { std::memcpy(to, from, bytes); }
            void download(void *to, const void *from, std::size_t bytes) override { std::memcpy(to, from, bytes); }

            void execute(const Circuit *graph, const Buffer &inputs, const Buffer &outputs, const Circuit &, fbt_device &reading) override
            {
                auto pool = take(NS::AutoreleasePool::alloc()->init());
                {
                    std::lock_guard lock(m_resources->guard);
                    m_resources->set->commit();
                }

                m_allocator->reset();
                m_command->beginCommandBuffer(m_allocator.get());
                auto *encoder = m_command->computeCommandEncoder();
                m_arguments->setAddress(std::bit_cast<MTL::GPUAddress>(graph), 0);
                m_arguments->setAddress(std::bit_cast<MTL::GPUAddress>(inputs.device.device), 1);
                m_arguments->setAddress(std::bit_cast<MTL::GPUAddress>(outputs.device.device), 2);
                encoder->setArgumentTable(m_arguments.get());
                const auto count = static_cast<const Job *>(inputs.host.get())->windows;
                encode(encoder, count, reading.batch);
                encoder->endEncoding();
                m_command->endCommandBuffer();

                auto options = take(MTL4::CommitOptions::alloc()->init());
                options->addFeedbackHandler(
                    [this](MTL4::CommitFeedback *feedback)
                    {
                        m_failed  = feedback->error() != nullptr;
                        m_elapsed = static_cast<float>(1000.0 * (feedback->GPUEndTime() - feedback->GPUStartTime()));
                        m_complete.release();
                    });

                const auto *command = m_command.get();
                m_queue->commit(&command, 1, options.get());
                const auto start = Clock::now();
                m_complete.acquire();
                const auto end = Clock::now();

                if (m_failed)
                {
                    throw std::runtime_error("Metal 4 dispatch failed");
                }

                reading.sync_ms   = std::chrono::duration<float, std::milli>(end - start).count();
                reading.kernel_ms = m_elapsed;
                const auto wall   = std::chrono::duration<float, std::milli>(end - m_previous).count();
                reading.busy      = reading.dispatches && wall > 0.0f && m_elapsed > 0.0f ? ccm::ext::clamp(m_elapsed / wall, 0.0f, 1.0f) : -1.0f;
                m_previous        = end;
                reading.dispatches += 2 + 2 * count;
            }

        private:
            std::uint32_t *windows() const { return static_cast<std::uint32_t *>(m_windows.get()); }

            void encode(MTL4::ComputeCommandEncoder *encoder, std::uint32_t count, std::uint32_t brains) const
            {
                const auto dispatch = [&](const auto &pipeline, std::uint32_t threads)
                {
                    encoder->setComputePipelineState(pipeline.get());
                    encoder->dispatchThreadgroups(MTL::Size{threads / m_width, brains, 1}, MTL::Size{m_width, 1, 1});
                    encoder->barrierAfterEncoderStages(MTL::StageDispatch, MTL::StageDispatch, MTL4::VisibilityOptionDevice);
                };

                dispatch(m_open, m_width);
                for (std::uint32_t window = 0; window < count; ++window)
                {
                    m_arguments->setAddress(std::bit_cast<MTL::GPUAddress>(static_cast<std::uint32_t *>(m_windows.device) + window), 3);
                    dispatch(m_advance, lanes);
                    dispatch(m_deliver, lanes);
                }

                dispatch(m_settle, lanes);
            }

            NS::SharedPtr<MTL::Device> m_device;
            NS::SharedPtr<MTL::ComputePipelineState> m_open;
            NS::SharedPtr<MTL::ComputePipelineState> m_advance;
            NS::SharedPtr<MTL::ComputePipelineState> m_deliver;
            NS::SharedPtr<MTL::ComputePipelineState> m_settle;
            NS::SharedPtr<MTL4::ArgumentTable> m_arguments;
            NS::SharedPtr<MTL4::CommandAllocator> m_allocator;
            NS::SharedPtr<MTL4::CommandQueue> m_queue;
            NS::SharedPtr<MTL4::CommandBuffer> m_command;
            std::shared_ptr<Resources> m_resources = std::make_shared<Resources>();
            Allocation m_windows;
            unsigned m_width                       = 0;
            Clock::time_point m_previous{};
            std::binary_semaphore m_complete{0};
            bool m_failed   = false;
            float m_elapsed = 0.0f;
        };
    }

    std::unique_ptr<Transport> open_metal(fbt_device &device)
    {
        auto pool = take(NS::AutoreleasePool::alloc()->init());
        return std::make_unique<Metal>(device);
    }

    bool metal_available()
    {
        auto pool = take(NS::AutoreleasePool::alloc()->init());
        return take(MTL::CreateSystemDefaultDevice())->supportsFamily(MTL::GPUFamilyMetal4);
    }
}
