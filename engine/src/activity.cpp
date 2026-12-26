#include "activity.hpp"
#include "amx_product.hpp"
#include "plasticity.hpp"

#include <ccmath/ext/clamp.hpp>
#include <ccmath/math/compare/isfinite.hpp>
#include <ccmath/math/power/sqrt.hpp>

#include <algorithm>
#include <limits>
#include <numeric>
#include <span>
#include <vector>

namespace fbt::activity
{
    namespace
    {
        void product(const float *rows, std::uint32_t channels, std::uint32_t samples, float *matrix)
        {
            for (std::uint32_t i = 0; i < channels; ++i)
            {
                const auto *left = rows + i * samples;
                for (std::uint32_t j = 0; j <= i; ++j)
                {
                    const auto *right        = rows + j * samples;
                    const auto dot           = std::inner_product(left, left + samples, right, 0.0);
                    matrix[i * channels + j] = matrix[j * channels + i] = static_cast<float>(dot);
                }
            }
        }
    }

    Capture::Capture(std::uint32_t channels) : m_neurons(channels), m_counts(channels * capacity) {}

    bool Capture::select(const Graph &graph, const MushroomBody &circuit, std::int64_t *body_ids)
    {
        const auto half = m_neurons.size() / 2;
        for (std::size_t side = 0; side < 2; ++side)
        {
            const auto &pool = circuit.projection[side];
            if (pool.size() < half)
            {
                return false;
            }

            for (std::size_t i = 0; i < half; ++i)
            {
                const auto index = side * half + i;
                m_neurons[index] = pool[i * pool.size() / half];
                body_ids[index]  = graph.body_id[m_neurons[index]];
            }
        }

        return true;
    }

    void Capture::record(std::span<const std::uint32_t> counts, const fbt_command &command)
    {
        const auto next = m_write.load(std::memory_order_relaxed);
        if (next - m_read.load(std::memory_order_acquire) == capacity)
        {
            m_missed.fetch_add(1, std::memory_order_relaxed);
            return;
        }

        const auto slot = next % capacity;
        m_samples[slot] = {command.neural_step, command.slice_steps};

        auto *out = m_counts.data() + slot * m_neurons.size();
        for (std::size_t i = 0; i < m_neurons.size(); ++i)
        {
            out[i] = counts[m_neurons[i]];
        }

        m_write.store(next + 1, std::memory_order_release);
    }

    fbt_status Capture::read(std::span<std::uint32_t> counts, std::uint64_t &step, std::uint32_t &steps, std::uint32_t &missed)
    {
        if (m_closed.load())
        {
            return FBT_WRONG_STATE;
        }

        if (counts.size() != m_neurons.size())
        {
            return FBT_BAD_ARGUMENT;
        }

        const auto next = m_read.load(std::memory_order_relaxed);
        if (next == m_write.load(std::memory_order_acquire))
        {
            return FBT_CAPACITY;
        }

        const auto slot = next % capacity;
        std::copy_n(m_counts.data() + slot * counts.size(), counts.size(), counts.data());
        step   = m_samples[slot].step;
        steps  = m_samples[slot].steps;
        missed = m_missed.load(std::memory_order_relaxed);
        m_read.store(next + 1, std::memory_order_release);
        return FBT_OK;
    }

    fbt_status correlate(std::uint32_t backend, const float *readings, std::uint32_t channels, std::uint32_t samples, float *matrix, std::uint32_t &used)
    {
        if (backend < FBT_BACKEND_SCALAR || backend > FBT_BACKEND_CUDA || channels == 0 || channels > 1024 || samples < 2 || samples > 4096)
        {
            return FBT_BAD_ARGUMENT;
        }

        std::vector<float> rows(channels * samples);
        std::vector<bool> varying(channels);
        for (std::uint32_t i = 0; i < channels; ++i)
        {
            const std::span channel(readings + i * samples, samples);
            const auto mean = std::accumulate(channel.begin(), channel.end(), 0.0) / samples;
            if (!ccm::isfinite(mean))
            {
                return FBT_BAD_ARGUMENT;
            }

            double length = 0;
            for (const float reading: channel)
            {
                const auto centered = reading - mean;
                length += centered * centered;
            }

            if (length == 0)
            {
                continue;
            }

            varying[i]       = true;
            const auto scale = 1.0 / ccm::sqrt(length);
            for (std::uint32_t j = 0; j < samples; ++j)
            {
                rows[i * samples + j] = static_cast<float>((channel[j] - mean) * scale);
            }
        }

        used = FBT_BACKEND_SCALAR;
#if defined(FBT_ENABLE_METAL)
        if ((backend == FBT_BACKEND_AUTO || backend == FBT_BACKEND_METAL) && mps(rows.data(), channels, samples, matrix))
        {
            used = FBT_BACKEND_METAL;
        }
#elif defined(FBT_ENABLE_HIP)
        if ((backend == FBT_BACKEND_AUTO || backend == FBT_BACKEND_HIP) && hipblas(rows.data(), channels, samples, matrix))
        {
            used = FBT_BACKEND_HIP;
        }
#endif
        if (used == FBT_BACKEND_SCALAR && !amx_product(rows.data(), channels, samples, matrix))
        {
            product(rows.data(), channels, samples, matrix);
        }

        for (std::uint32_t i = 0; i < channels; ++i)
        {
            for (std::uint32_t j = 0; j < channels; ++j)
            {
                auto &value = matrix[i * channels + j];
                value       = varying[i] && varying[j] ? ccm::ext::clamp(value, -1.0f, 1.0f) : std::numeric_limits<float>::quiet_NaN();
            }
        }

        return FBT_OK;
    }
}
