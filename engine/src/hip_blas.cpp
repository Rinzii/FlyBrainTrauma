#include "activity.hpp"
#include "hip_api.hpp"

#include <hipblas/hipblas.h>
#include <mutex>

namespace fbt::activity
{
    namespace
    {
        namespace hip = gpu::hip;

        void check(hipblasStatus_t status)
        {
            if (status != HIPBLAS_STATUS_SUCCESS)
            {
                throw std::runtime_error("hipBLAS failed");
            }
        }

        class Product
        {
        public:
            ~Product()
            {
                if (api->index < 0)
                {
                    return;
                }

                static_cast<void>(api->hipSetDevice(api->index));
                if (stream)
                {
                    static_cast<void>(api->hipStreamSynchronize(stream));
                }

                if (handle)
                {
                    static_cast<void>(destroy(handle));
                }

                if (stream)
                {
                    static_cast<void>(api->hipStreamDestroy(stream));
                }
            }

            void run(const float *rows, int channels, int samples, float *matrix)
            {
                if (!handle)
                {
                    hip::select(*api);
                    hip::check(api->hipStreamCreateWithFlags(&stream, hipStreamNonBlocking));
                    check(create(&handle));
                    check(set_stream(handle, stream));
                }

                hip::check(api->hipSetDevice(api->index));
                const auto source_bytes  = sizeof(float) * static_cast<std::size_t>(channels * samples);
                const auto product_bytes = sizeof(float) * static_cast<std::size_t>(channels * channels);
                if (capacity < source_bytes + product_bytes)
                {
                    buffer   = hip::allocate(api, source_bytes + product_bytes, false);
                    capacity = source_bytes + product_bytes;
                }

                auto *x = static_cast<float *>(buffer.device);
                auto *y = x + channels * samples;
                hip::check(api->hipMemcpyAsync(x, rows, source_bytes, hipMemcpyHostToDevice, stream));

                const float alpha = 1;
                const float beta  = 0;
                check(multiply(handle, HIPBLAS_OP_T, HIPBLAS_OP_N, channels, channels, samples, &alpha, x, samples, x, samples, &beta, y, channels));
                hip::check(api->hipMemcpyAsync(matrix, y, product_bytes, hipMemcpyDeviceToHost, stream));
                hip::check(api->hipStreamSynchronize(stream));
            }

        private:
            std::shared_ptr<hip::Api> api = std::make_shared<hip::Api>();
            hip::Module library{hip::Library::blas};
            decltype(&hipblasCreate) create        = library.resolve<decltype(create)>("hipblasCreate");
            decltype(&hipblasDestroy) destroy      = library.resolve<decltype(destroy)>("hipblasDestroy");
            decltype(&hipblasSetStream) set_stream = library.resolve<decltype(set_stream)>("hipblasSetStream");
            decltype(&hipblasSgemm) multiply       = library.resolve<decltype(multiply)>("hipblasSgemm");
            hipStream_t stream{};
            hipblasHandle_t handle{};
            gpu::Allocation buffer;
            std::size_t capacity = 0;
        };
    }

    bool hipblas(const float *rows, std::uint32_t channels, std::uint32_t samples, float *matrix)
    {
        static std::mutex mutex;
        const std::lock_guard lock(mutex);
        static std::unique_ptr<Product> product;
        try
        {
            if (!product)
            {
                product = std::make_unique<Product>();
            }

            product->run(rows, static_cast<int>(channels), static_cast<int>(samples), matrix);
            return true;
        }
        catch (...)
        {
            product.reset();
            return false;
        }
    }
}
