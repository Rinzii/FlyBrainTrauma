#include "runtime.hpp"
#include "checkpoint.hpp"

#include <ccmath/math/basic/max.hpp>
#include <ccmath/math/basic/min.hpp>
#include <ccmath/math/compare/isfinite.hpp>

#include <algorithm>
#include <charconv>
#include <chrono>
#include <cstdlib>
#include <exception>
#include <filesystem>
#include <stdexcept>
#include <string>
#include <system_error>
#include <utility>

namespace fbt
{
    static std::uint32_t worker_limit(unsigned requested, unsigned reserve = 0)
    {
        const char *setting = requested ? nullptr : std::getenv("FBT_WORKERS");

        if (setting)
        {
            const auto *end   = setting + std::char_traits<char>::length(setting);
            const auto parsed = std::from_chars(setting, end, requested);

            if (parsed.ec != std::errc{} || parsed.ptr != end)
            {
                requested = 0;
            }
        }

        return HostBudget::workers(std::thread::hardware_concurrency(), requested, reserve);
    }

    fbt_device Engine::cpu_device(Compute settings)
    {
        fbt_device device{};
        device.requested = settings.backend;
        device.backend   = FBT_BACKEND_SCALAR;
        device.threads   = settings.workers;
        device.fallback  = settings.backend == FBT_BACKEND_SCALAR ? FBT_DEVICE_READY : FBT_DEVICE_NOT_BUILT;
        device.busy      = -1.0f;
        std::ranges::copy("CPU", device.name);
        return device;
    }

    Engine::Engine(const fbt_engine_config &config) :
        m_command_capacity(config.command_capacity), m_compute{config.backend, worker_limit(0), 0}, m_frames(config.frame_capacity)
    {
        for (Frame &frame: m_frames)
        {
            frame.records.resize(config.records_per_frame);
            frame.experiences.resize(config.records_per_frame);
        }

        m_front.reserve(m_command_capacity);
        m_back.reserve(m_command_capacity);
        m_device = cpu_device(m_compute);
        m_worker = std::thread([this] { work(); });
    }

    Engine::~Engine()
    {
        {
            std::lock_guard lock(m_mutex);
            m_stopping = true;
        }

        m_wake.notify_all();
        m_space.notify_all();
        if (m_worker.joinable())
        {
            m_worker.join();
        }
    }

    fbt_schedule Engine::schedule()
    {
        std::lock_guard lock(m_mutex);
        auto reading      = m_schedule;
        reading.workers   = m_compute.workers;
        reading.gpu_limit = m_device.backend == FBT_BACKEND_SCALAR ? 0u : m_compute.gpu_limit;
        reading.reserve   = m_compute.reserve;
        return reading;
    }

    fbt_status Engine::configure(
        std::uint32_t backend, std::uint32_t workers, std::uint32_t threads, std::uint32_t reserve, std::uint32_t gpu_limit, std::uint64_t *ticket)
    {
        Compute settings{backend, worker_limit(workers, reserve), threads, reserve, backend == FBT_BACKEND_SCALAR ? 0u : gpu_limit};
        std::lock_guard lock(m_mutex);
        if (m_stopping || (ticket && !m_graph))
        {
            return FBT_WRONG_STATE;
        }

        if (ticket)
        {
            *ticket = settings.ticket = ++m_ticket;
        }

        if (!m_graph)
        {
            m_compute = settings;
            m_device  = cpu_device(settings);
        }
        else
        {
            if (m_pending && m_pending->ticket)
            {
                m_schedule.rejected = m_pending->ticket;
            }

            m_pending = settings;
            m_wake.notify_one();
        }

        return FBT_OK;
    }

    fbt_status Engine::load_graph(const char *utf8_path)
    {
        {
            std::lock_guard lock(m_mutex);
            if (m_graph || m_stopping)
            {
                return FBT_WRONG_STATE;
            }
        }

        std::u8string text;
        for (const char *c = utf8_path; *c != '\0'; ++c)
        {
            text.push_back(static_cast<char8_t>(*c));
        }

        auto loaded = load_graph_file(std::filesystem::path(text));
        if (!loaded)
        {
            return FBT_BAD_ARGUMENT;
        }

        auto wiring = looming_wiring(*loaded);
        if (!wiring)
        {
            return FBT_BAD_ARGUMENT;
        }

        m_graph  = std::make_shared<Graph>(std::move(*loaded));
        m_wiring = std::make_shared<BrainWiring>(std::move(*wiring));
        if (m_device.requested != FBT_BACKEND_SCALAR)
        {
            m_gpu   = gpu::open(*m_graph, *m_wiring, m_device, m_compute.threads, m_stage);
            m_stage = "idle";
        }

        std::lock_guard lock(m_mutex);
        m_stats.graph_checksum = m_graph->checksum;
        m_stats.motor_map_hash = motor_map_hash();

        return FBT_OK;
    }

    std::unique_ptr<Engine::Slot> Engine::make_slot(const fbt_brain_config &config)
    {
        auto slot    = std::make_unique<Slot>();
        slot->config = config;
        slot->identity = std::make_shared<const std::uint64_t>(config.brain_id);
        slot->brain  = std::make_unique<Brain>(*m_graph, config.seed, *m_wiring);
        update_memory(slot.get());

        return slot;
    }

    fbt_status Engine::create_brain(const fbt_brain_config &config)
    {
        if (!m_graph)
        {
            return FBT_WRONG_STATE;
        }

        {
            std::lock_guard lock(m_mutex);
            if (m_stopping)
            {
                return FBT_WRONG_STATE;
            }

            for (const std::unique_ptr<Slot> &slot: m_slots)
            {
                if (slot->released)
                {
                    continue;
                }

                if (slot->config.brain_id == config.brain_id)
                {
                    return FBT_BAD_ARGUMENT;
                }
            }
        }

        auto slot = make_slot(config);

        // This brain should skip any frames we already submitted.
        std::lock_guard lock(m_mutex);
        slot->first_step = m_stats.steps_owed;
        m_slots.push_back(std::move(slot));

        return FBT_OK;
    }

    void Engine::Slot::end_trace()
    {
        if (auto capture = trace.lock())
        {
            capture->close();
        }

        trace.reset();
    }

    fbt_status Engine::observe(std::uint64_t brain_id, const std::shared_ptr<activity::Capture> &trace, std::int64_t *body_ids)
    {
        if (!m_wiring || !m_wiring->mushroom || !trace->select(*m_graph, *m_wiring->mushroom, body_ids))
        {
            return FBT_UNSUPPORTED;
        }

        std::lock_guard lock(m_mutex);
        for (auto &slot: m_slots)
        {
            if (slot->released || slot->config.brain_id != brain_id)
            {
                continue;
            }

            if (m_stopping || slot->replacing)
            {
                return FBT_WRONG_STATE;
            }

            slot->end_trace();
            slot->trace = trace;
            return FBT_OK;
        }

        return FBT_BAD_ARGUMENT;
    }

    fbt_status Engine::release_brain(std::uint64_t brain_id)
    {
        std::lock_guard lock(m_mutex);
        for (const std::unique_ptr<Slot> &slot: m_slots)
        {
            if (!slot->released && slot->config.brain_id == brain_id)
            {
                slot->released = true;
                slot->end_trace();
                std::erase_if(m_back, [brain_id](const fbt_command &command) { return command.brain_id == brain_id; });
                m_released = true;
                m_wake.notify_one();

                return FBT_OK;
            }
        }

        return FBT_BAD_ARGUMENT;
    }

    fbt_status Engine::reset(std::optional<std::uint64_t> brain_id)
    {
        std::vector<std::unique_ptr<Slot>> fresh;
        std::unique_lock lock(m_mutex);
        if (!m_graph || m_begun || m_polled || m_stopping)
        {
            return FBT_WRONG_STATE;
        }

        const auto selected = [&](const auto &slot) { return !slot->released && (!brain_id || slot->config.brain_id == *brain_id); };
        if (brain_id && std::ranges::none_of(m_slots, selected))
        {
            return FBT_BAD_ARGUMENT;
        }

        m_idle.wait(lock, [this] { return m_size == 0 && m_transfers.empty() && !m_switching; });
        if (m_stopping)
        {
            return FBT_WRONG_STATE;
        }

        for (const auto &slot: m_slots)
        {
            if (selected(slot))
            {
                auto replacement        = make_slot(slot->config);
                replacement->first_step = m_stats.steps_completed;
                replacement->muted.store(slot->muted.load(std::memory_order_relaxed), std::memory_order_relaxed);
                fresh.push_back(std::move(replacement));
            }
        }

        auto replacement = fresh.begin();
        for (auto &slot: m_slots)
        {
            if (selected(slot))
            {
                slot.swap(*replacement++);
            }
        }

        std::erase_if(m_back, [&](const fbt_command &command) { return !brain_id || command.brain_id == *brain_id; });
        m_active.clear();

        return FBT_OK;
    }

    fbt_status Engine::rouse(std::uint64_t brain_id)
    {
        std::lock_guard lock(m_mutex);
        for (const std::unique_ptr<Slot> &slot: m_slots)
        {
            if (!slot->released && slot->config.brain_id == brain_id)
            {
                slot->roused.store(true, std::memory_order_relaxed);

                return FBT_OK;
            }
        }

        return FBT_BAD_ARGUMENT;
    }

    fbt_status Engine::mute(std::uint64_t brain_id, bool muted)
    {
        std::lock_guard lock(m_mutex);
        for (const std::unique_ptr<Slot> &slot: m_slots)
        {
            if (!slot->released && slot->config.brain_id == brain_id)
            {
                slot->muted.store(muted, std::memory_order_relaxed);

                return FBT_OK;
            }
        }

        return FBT_BAD_ARGUMENT;
    }

    fbt_status Engine::frame_begin(const fbt_frame_header &header, fbt_observation **records, std::uint32_t *capacity, bool wait)
    {
        if (header.steps_owed == 0 || header.steps_owed > FBT_MAX_STEPS_PER_FRAME || header.steps_owed % FBT_STEPS_PER_WINDOW != 0)
        {
            return FBT_BAD_ARGUMENT;
        }

        std::unique_lock lock(m_mutex);
        if (wait && !m_begun)
        {
            m_space.wait(lock, [this] { return m_stopping || m_size < m_frames.size(); });
        }

        if (m_begun || m_stopping)
        {
            return FBT_WRONG_STATE;
        }

        if (m_size == m_frames.size())
        {
            ++m_stats.frames_refused;

            return FBT_CAPACITY;
        }

        Frame &frame = m_frames[(m_head + m_size) % m_frames.size()];
        frame.header = header;
        frame.extended = false;
        frame.count  = 0;
        m_begun       = true;
        *records     = frame.records.data();
        *capacity    = static_cast<std::uint32_t>(frame.records.size());

        return FBT_OK;
    }

    fbt_status Engine::experiences(fbt_experience **records)
    {
        std::lock_guard lock(m_mutex);
        if (!m_begun || m_stopping)
        {
            return FBT_WRONG_STATE;
        }

        Frame &frame = m_frames[(m_head + m_size) % m_frames.size()];
        if (!frame.extended)
        {
            std::ranges::fill(frame.experiences, fbt_experience{});
            frame.extended = true;
        }

        *records = frame.experiences.data();

        return FBT_OK;
    }

    fbt_status Engine::memory(std::uint64_t brain_id, fbt_memory *reading)
    {
        std::lock_guard lock(m_mutex);
        for (const auto &slot: m_slots)
        {
            if (!slot->released && slot->config.brain_id == brain_id)
            {
                *reading = slot->memory;

                return FBT_OK;
            }
        }

        return FBT_BAD_ARGUMENT;
    }

    fbt_status Engine::frame_submit(std::uint32_t count)
    {
        std::lock_guard lock(m_mutex);
        if (!m_begun || m_stopping)
        {
            return FBT_WRONG_STATE;
        }

        // A refused count still ends the frame.
        m_begun       = false;
        Frame &frame = m_frames[(m_head + m_size) % m_frames.size()];
        if (count > frame.records.size())
        {
            return FBT_BAD_ARGUMENT;
        }

        frame.count = count;
        ++m_size;
        ++m_stats.frames_submitted;
        m_stats.steps_owed += frame.header.steps_owed;
        m_wake.notify_one();

        return FBT_OK;
    }

    fbt_status Engine::poll(const fbt_command **records, std::uint32_t *count, fbt_poll_status *status)
    {
        std::lock_guard lock(m_mutex);
        if (m_polled)
        {
            return FBT_WRONG_STATE;
        }

        std::swap(m_front, m_back);
        m_polled                     = true;
        *records                    = m_front.data();
        *count                      = static_cast<std::uint32_t>(m_front.size());
        status->newest_update_index = m_newest_update;
        status->lag_steps           = m_stats.steps_owed - m_stats.steps_completed;
        status->frames_refused      = m_stats.frames_refused;
        status->queued_frames       = static_cast<std::uint32_t>(m_size);
        status->reserved            = 0;

        return FBT_OK;
    }

    fbt_status Engine::release_commands()
    {
        std::lock_guard lock(m_mutex);
        if (!m_polled)
        {
            return FBT_WRONG_STATE;
        }

        m_front.clear();
        m_polled = false;

        return FBT_OK;
    }

    bool Engine::stop(std::uint32_t timeout_ms)
    {
        std::unique_lock lock(m_mutex);
        m_stopping = true;
        m_wake.notify_all();
        m_space.notify_all();

        if (!m_exited_signal.wait_for(lock, std::chrono::milliseconds(timeout_ms), [this] { return m_exited; }))
        {
            return false;
        }

        lock.unlock();
        if (m_worker.joinable())
        {
            m_worker.join();
        }

        return true;
    }

    void Engine::wait_past(std::uint64_t steps)
    {
        std::unique_lock lock(m_mutex);
        m_progress.wait(lock, [&] { return m_exited || m_worker_error || m_stats.steps_completed > steps; });
    }

    fbt_device Engine::device()
    {
        std::lock_guard lock(m_mutex);
        auto device   = m_device;
        device.queued = static_cast<std::uint32_t>(m_size);

        return device;
    }

    fbt_status Engine::stats(fbt_stats &reading)
    {
        std::lock_guard lock(m_mutex);
        reading = m_stats;
        return m_worker_error ? FBT_INTERNAL : FBT_OK;
    }

    void Engine::worker_detail(char *detail, std::uint32_t capacity)
    {
        std::lock_guard lock(m_mutex);
        std::string message = m_stage.load(std::memory_order_relaxed);
        if (const auto failure = m_worker_error ? m_worker_error : m_setup_error)
        {
            try
            {
                std::rethrow_exception(failure);
            }
            catch (const std::exception &error)
            {
                message += ": ";
                message += error.what();
            }
            catch (...)
            {
                message += ": unknown native exception";
            }
        }

        const auto size = ccm::min<std::size_t>(capacity - 1, message.size());
        std::copy_n(message.data(), size, detail);
        detail[size] = '\0';
    }

    void Engine::update_memory(Slot *slot)
    {
        const auto &reading = slot->brain->memory().reading();
        slot->memory        = {slot->brain->network().step_index(),
            reading.pairings,
            reading.modified,
            reading.kenyon_spikes,
            reading.output_spikes[0],
            reading.output_spikes[1],
            reading.dopamine[0],
            reading.dopamine[1],
            reading.valence[0],
            reading.valence[1],
            reading.labile,
            reading.stable,
            reading.fatigue,
            reading.consolidated,
            reading.forgotten,
            static_cast<std::uint32_t>(slot->brain->memory().traces().size())};
    }

    fbt_status Engine::snapshot(std::uint64_t brain_id, const std::shared_ptr<Snapshot> &request)
    {
        std::lock_guard lock(m_mutex);
        if (m_stopping || m_begun)
        {
            return FBT_WRONG_STATE;
        }

        for (auto &slot: m_slots)
        {
            if (slot->released || slot->config.brain_id != brain_id)
            {
                continue;
            }

            request->graph    = m_graph;
            request->wiring   = m_wiring;
            request->identity = slot->identity;
            request->seed     = slot->config.seed;
            if (!request->loading)
            {
                m_transfers.push_back({m_stats.steps_owed, slot.get(), request});
                ++slot->pending;
                m_wake.notify_one();
            }

            return FBT_OK;
        }

        return FBT_BAD_ARGUMENT;
    }

    fbt_status Engine::install(const std::shared_ptr<Snapshot> &request)
    {
        std::lock_guard lock(m_mutex);
        if (m_stopping || m_begun || m_polled || !request->loading || request->status.load() != FBT_OK || !request->replacement)
        {
            return FBT_WRONG_STATE;
        }

        for (auto &slot: m_slots)
        {
            // Comparing IDs would let a load started before a reset overwrite the new brain.
            if (slot->released || slot->identity != request->identity || slot->replacing)
            {
                continue;
            }

            const auto id = slot->config.brain_id;
            auto next     = std::make_shared<const std::uint64_t>(id);
            m_transfers.push_back({m_stats.steps_owed, slot.get(), request});
            request->status.store(FBT_WRONG_STATE);
            slot->identity = std::move(next);
            slot->end_trace();
            ++slot->pending;
            slot->replacing = true;
            std::erase_if(m_back, [id](const auto &command) { return command.brain_id == id; });
            m_wake.notify_one();

            return FBT_OK;
        }

        return FBT_BAD_ARGUMENT;
    }

    void Engine::transfer(std::unique_lock<std::mutex> &lock)
    {
        auto [boundary, slot, request] = m_transfers.front();
        if (request->loading)
        {
            auto previous  = std::move(slot->resident);
            slot->resident = {};
            lock.unlock();
            previous = {};
            lock.lock();
            slot->brain.swap(request->replacement);
            slot->brain->set_muted(slot->muted.load());
            slot->command   = {};
            slot->sequence  = 0;
            slot->replacing = false;
            update_memory(slot);
        }
        else
        {
            lock.unlock();
            try
            {
                if (m_gpu)
                {
                    m_gpu->materialize(*slot->brain, slot->resident);
                }

                request->bytes = Checkpoint::capture(*slot->brain);
                request->status.store(FBT_OK);
            }
            catch (...)
            {
                request->status.store(FBT_INTERNAL);
            }

            lock.lock();
        }

        --slot->pending;
        m_released |= slot->released;
        m_transfers.pop_front();
        if (m_transfers.empty() && m_size == 0)
        {
            m_idle.notify_all();
        }

        lock.unlock();
        request.reset();
        lock.lock();
    }

    void Engine::reconfigure(std::unique_lock<std::mutex> &lock, Compute next, bool limited)
    {
        m_setup_error          = {};
        const bool same_driver = !limited && !m_limited_at && m_compute.backend == next.backend &&
                                 (next.backend == FBT_BACKEND_SCALAR || (m_gpu && m_compute.threads == next.threads));
        if (same_driver)
        {
            m_budget           = {};
            m_compute = next;
            m_schedule.applied = next.ticket;
            if (!m_gpu)
            {
                m_device.threads = next.workers;
            }

            return;
        }

        m_switching = true;
        m_stage     = "preparing backend";
        auto device = cpu_device(next);
        try
        {
            m_active.clear();
            for (const auto &slot: m_slots)
            {
                if (slot->resident.storage)
                {
                    m_active.push_back(slot.get());
                }
            }

            lock.unlock();
            std::unique_ptr<gpu::Batch> replacement;
            if (limited)
            {
                device.fallback = FBT_DEVICE_HEADROOM;
            }
            else if (next.backend != FBT_BACKEND_SCALAR)
            {
                replacement = gpu::open(*m_graph, *m_wiring, device, next.threads, m_stage, next.ticket && next.backend != FBT_BACKEND_AUTO);
                if (!replacement && next.ticket && next.backend != FBT_BACKEND_AUTO)
                {
                    throw std::runtime_error("Requested accelerator unavailable");
                }
            }

            for (auto *slot: m_active)
            {
                m_gpu->materialize(*slot->brain, slot->resident);
            }

            for (auto *slot: m_active)
            {
                slot->resident = {};
            }

            m_stage = "releasing previous backend";
            m_gpu = std::move(replacement);
            lock.lock();
            m_stage      = "idle";
            m_budget     = {};
            m_limited_at = limited ? m_measurement.batch : 0;
            m_schedule.migrations += m_active.size();
            m_schedule.applied = next.ticket;
            m_compute = next;
            m_device           = device;
        }
        catch (...)
        {
            if (!lock.owns_lock())
            {
                lock.lock();
            }

            m_setup_error       = std::current_exception();
            m_schedule.rejected = next.ticket;
            if (!next.ticket)
            {
                m_device.fallback = FBT_DEVICE_FAULT;
            }
        }

        m_switching = false;
        m_idle.notify_all();
    }

    void Engine::work()
    {
        std::unique_lock lock(m_mutex);
        while (true)
        {
            m_wake.wait(lock, [this] { return m_stopping || m_pending || m_released || m_size > 0 || !m_transfers.empty(); });
            if (!m_transfers.empty() && m_transfers.front().boundary <= m_stats.steps_completed)
            {
                transfer(lock);
                continue;
            }

            if (m_stopping && m_size == 0)
            {
                break;
            }

            if (m_pending && !m_stopping)
            {
                const auto next = *m_pending;
                m_pending.reset();
                reconfigure(lock, next);
                continue;
            }

            if (m_released)
            {
                for (std::unique_ptr<Slot> &slot: m_slots)
                {
                    if (slot->released && slot->pending == 0)
                    {
                        m_retired.push_back(std::move(slot));
                    }
                }

                std::erase(m_slots, nullptr);
                m_released = false;

                if (m_limited_at && !m_stopping && m_slots.size() * 4 <= m_limited_at * 3)
                {
                    m_pending = m_compute;
                }

                lock.unlock();
                m_retired.clear();
                lock.lock();
                continue;
            }

            m_active.clear();
            for (const std::unique_ptr<Slot> &slot: m_slots)
            {
                if (slot->first_step > m_stats.steps_completed)
                {
                    break;
                }

                m_active.push_back(slot.get());
            }

            const Frame &frame = m_frames[m_head];
            m_measurement       = m_device;
            m_measurement.batch = static_cast<std::uint32_t>(m_active.size());
            m_frame_cost        = m_schedule;
            m_frame_cost.cpu_ms = m_frame_cost.gpu_ms = m_frame_cost.overlap_ms = 0;
            lock.unlock();
            const auto started = std::chrono::steady_clock::now();
            try
            {
                m_stage = "processing frame";
                process(frame);
#if defined(FBT_WORKER_TESTS)
                extern void wait_before_publish(std::uint64_t update);
                wait_before_publish(frame.header.update_index);
#endif
            }
            catch (...)
            {
                lock.lock();
                m_worker_error    = std::current_exception();
                m_stopping        = true;
                m_size            = 0;
                m_device.fallback = FBT_DEVICE_FAULT;
                for (auto &transfer: m_transfers)
                {
                    transfer.request->status.store(FBT_INTERNAL);
                }

                m_transfers.clear();
                m_space.notify_all();
                m_idle.notify_all();
                m_progress.notify_all();
                break;
            }

            m_measurement.worker_ms = std::chrono::duration<float, std::milli>(std::chrono::steady_clock::now() - started).count();
            lock.lock();
            m_stage               = "idle";
            m_device = m_measurement;
            m_frame_cost.rejected = m_schedule.rejected;
            m_schedule            = m_frame_cost;

            for (Slot *slot: m_active)
            {
                const fbt_command &command = slot->command;
                update_memory(slot);

                ++m_stats.slices_completed;
                m_stats.slice_wall_ms_total += command.slice_wall_ms;
                m_stats.slice_wall_ms_max = ccm::max(m_stats.slice_wall_ms_max, static_cast<double>(command.slice_wall_ms));

                if (!slot->released && !slot->replacing)
                {
                    publish(command);

                    if (auto trace = slot->trace.lock())
                    {
                        trace->record(slot->brain->network().counts(), command);
                    }
                }
            }

            m_stats.records_rejected += m_rejected;
            m_stats.steps_completed += frame.header.steps_owed;
            m_newest_update = frame.header.update_index;
            m_head          = (m_head + 1) % m_frames.size();
            --m_size;
            m_progress.notify_all();

            if (m_size + 1 == m_frames.size())
            {
                m_space.notify_one();
            }

            if (m_gpu && !m_pending && !m_stopping && m_compute.backend == FBT_BACKEND_AUTO && m_compute.reserve)
            {
                m_budget.measure(m_device, frame.header.steps_owed, m_compute.reserve);
                if (HostBudget::out_of_memory(m_device, m_compute.reserve, m_gpu->working_set()))
                {
                    reconfigure(lock, m_compute, true);
                }
            }

            if (m_size == 0)
            {
                m_idle.notify_one();
            }
        }

        m_done = true;
        ++m_generation;
        m_dispatch.notify_all();
        lock.unlock();
        for (auto &helper: m_helpers)
        {
            helper.join();
        }

        lock.lock();
        m_exited = true;
        m_exited_signal.notify_all();
        m_progress.notify_all();
    }

    void Engine::process(const Frame &frame)
    {
        m_rejected = 0;
        for (Slot *slot: m_active)
        {
            slot->observation = nullptr;
            slot->experience  = {};
        }

        for (std::uint32_t r = 0; r < frame.count; ++r)
        {
            if (!accept(frame, r))
            {
                ++m_rejected;
            }
        }

        partition();
        dispatch(frame);
    }

    void Engine::partition()
    {
        m_cpu_slots.clear();
        m_gpu_slots.clear();
        m_jobs.clear();
        const auto quota = m_gpu ? ccm::min<std::size_t>(ccm::min(m_compute.gpu_limit, m_budget.room()), m_active.size()) : 0;
        for (auto *slot: m_active)
        {
            if (slot->resident.storage && m_gpu_slots.size() < quota)
            {
                m_gpu_slots.push_back(slot);
            }
            else
            {
                m_cpu_slots.push_back(slot);
            }
        }

        while (m_gpu_slots.size() < quota)
        {
            auto *slot = m_cpu_slots.back();
            m_cpu_slots.pop_back();
            m_gpu_slots.push_back(slot);
            m_frame_cost.migrations += slot->sequence != 0;
        }

        for (auto *slot: m_cpu_slots)
        {
            if (slot->resident.storage)
            {
                m_gpu->materialize(*slot->brain, slot->resident);
                slot->resident = {};
                ++m_frame_cost.migrations;
            }
        }

        for (auto *slot: m_gpu_slots)
        {
            m_jobs.push_back(input(slot));
        }

        m_frame_cost.cpu_brains = static_cast<std::uint32_t>(m_cpu_slots.size());
        m_frame_cost.gpu_brains = static_cast<std::uint32_t>(m_gpu_slots.size());
    }

    void Engine::dispatch(const Frame &frame)
    {
        using Clock  = std::chrono::steady_clock;
        using Millis = std::chrono::duration<float, std::milli>;

        const auto cpu_start = Clock::now();
        const auto workers   = ccm::min<std::size_t>(m_cpu_slots.size(), m_compute.workers);
        m_next.store(0, std::memory_order_relaxed);
        const auto helpers = m_jobs.empty() && workers ? workers - 1 : workers;
        if (helpers)
        {
            std::unique_lock lock(m_mutex);
            m_participants = helpers;
            while (m_helpers.size() < m_participants)
            {
                try
                {
                    m_helpers.emplace_back(&Engine::assist, this, m_generation, m_helpers.size());
                }
                catch (const std::system_error &)
                {
                    m_participants = m_helpers.size();
                    break;
                }
            }

            m_running   = m_participants;
            m_first_cpu = Clock::time_point::max();
            m_last_cpu  = Clock::time_point::min();
            ++m_generation;
            lock.unlock();
            m_dispatch.notify_all();
        }

        const auto gpu_start = Clock::now();
        bool completed       = true;
        std::exception_ptr fault;
        if (!m_jobs.empty())
        {
            try
            {
                m_stage   = "preparing GPU batch";
                completed = m_gpu->advance(m_jobs, frame.header.steps_owed, m_measurement);
                m_stage   = "finishing GPU batch";
            }
            catch (...)
            {
                fault = std::current_exception();
            }
        }

        const auto gpu_end = Clock::now();
        if (!m_cpu_slots.empty())
        {
            if (!fault)
            {
                m_stage = "processing CPU slices";
            }
            if (m_jobs.empty() || !helpers || m_participants < workers)
            {
                run_slices(frame);
            }

            if (helpers)
            {
                std::unique_lock lock(m_mutex);
                m_finished.wait(lock, [this] { return m_running == 0; });
            }

            const auto end      = !m_jobs.empty() && helpers && m_participants == workers ? m_last_cpu : Clock::now();
            m_frame_cost.cpu_ms = Millis(end - cpu_start).count();
        }

        if (fault)
        {
            std::rethrow_exception(fault);
        }

        if (m_jobs.empty())
        {
            return;
        }

        if (!completed)
        {
            m_gpu.reset();
            m_measurement           = cpu_device(m_compute);
            m_measurement.fallback  = FBT_DEVICE_MEMORY;
            m_measurement.batch     = static_cast<std::uint32_t>(m_active.size());
            m_frame_cost.cpu_brains = m_measurement.batch;
            m_frame_cost.gpu_brains = 0;

            // The CPU brains have already advanced this frame.
            m_cpu_slots.swap(m_gpu_slots);
            m_next.store(0, std::memory_order_relaxed);
            run_slices(frame);
            m_frame_cost.cpu_ms = Millis(Clock::now() - cpu_start).count();
            return;
        }

        m_frame_cost.gpu_ms = Millis(gpu_end - gpu_start).count();
        if (helpers && m_participants != 0)
        {
            auto begin              = ccm::max(gpu_start, m_first_cpu);
            auto end                = ccm::min(gpu_end, m_last_cpu);
            m_frame_cost.overlap_ms = ccm::max(0.0f, Millis(end - begin).count());
        }

        for (std::size_t i = 0; i < m_jobs.size(); ++i)
        {
            record(m_gpu_slots[i], frame, m_jobs[i].output, m_frame_cost.gpu_ms);
        }
    }

    void Engine::assist(std::uint64_t generation, std::size_t index)
    {
        std::unique_lock lock(m_mutex);
        while (true)
        {
            m_dispatch.wait(lock, [&] { return generation != m_generation; });
            if (m_done)
            {
                return;
            }

            generation = m_generation;
            if (index >= m_participants)
            {
                continue;
            }

            const Frame &frame = m_frames[m_head];
            m_first_cpu        = ccm::min(m_first_cpu, std::chrono::steady_clock::now());
            lock.unlock();
            run_slices(frame);
            lock.lock();
            m_last_cpu = std::chrono::steady_clock::now();

            if (--m_running == 0)
            {
                m_finished.notify_one();
            }
        }
    }

    gpu::Slice Engine::input(Slot *slot)
    {
        slot->slice_muted = slot->muted.load(std::memory_order_relaxed);
        slot->brain->set_muted(slot->slice_muted);
        if (slot->roused.exchange(false, std::memory_order_relaxed))
        {
            slot->brain->rouse();
        }

        LoomingObservation observation;
        CrewStimulus crew;
        crew.experience = slot->experience;
        if (slot->observation != nullptr)
        {
            const float *values = slot->observation->values;
            observation         = {
                values[FBT_LOOMING_SIZE_DEG], values[FBT_LOOMING_EXPANSION_DEG_PER_S], values[FBT_LOOMING_BEARING_DEG], values[FBT_LOOMING_CONTRAST]};

            if (slot->observation->kind != FBT_OBSERVATION_LOOMING)
            {
                crew.left    = values[FBT_CREW_LEFT_STRENGTH];
                crew.right   = values[FBT_CREW_RIGHT_STRENGTH];
                crew.contact = slot->observation->kind == FBT_OBSERVATION_CONTACT;
            }
        }

        return {slot->brain.get(), &slot->resident, observation, crew};
    }

    void Engine::record(Slot *slot, const Frame &frame, const BrainSlice &slice, float wall_ms)
    {
        fbt_command command{};
        command.brain_id        = slot->config.brain_id;
        command.body_handle     = slot->config.body_handle;
        command.neural_step     = slot->brain->network().step_index();
        command.sequence        = ++slot->sequence;
        command.update_index    = frame.header.update_index;
        command.round_epoch     = frame.header.round_epoch;
        command.binding_version = slot->config.binding_version;
        command.slot            = 0;
        command.kind            = FBT_COMMAND_SWIM;
        command.flags           = slice.flags | (slot->slice_muted ? static_cast<std::uint32_t>(FBT_COMMAND_FLAG_MUTED) : 0u) |
                                  (slot->observation == nullptr ? static_cast<std::uint32_t>(FBT_COMMAND_FLAG_SILENT_INPUT) : 0u);
        command.thrust          = slice.thrust;
        command.turn            = slice.turn;
        command.approach        = slice.approach;
        command.act_hz          = slice.act_hz;

        const auto lit             = static_cast<std::size_t>(slice.drive.side);
        command.lc4_hz[lit]        = static_cast<float>(slice.drive.lc4_hz);
        command.lplc2_hz[lit]      = static_cast<float>(slice.drive.lplc2_hz);
        command.giant_fiber_spikes = slice.giant_fiber_spikes;
        command.turn_spikes[0]     = slice.turn_left_spikes;
        command.turn_spikes[1]     = slice.turn_right_spikes;
        command.slice_spikes       = slice.spikes;
        command.slice_steps        = frame.header.steps_owed;
        command.slice_wall_ms      = wall_ms;
        slot->command              = command;
    }

    void Engine::run_slices(const Frame &frame)
    {
        while (true)
        {
            const auto index = m_next.fetch_add(1, std::memory_order_relaxed);
            if (index >= m_cpu_slots.size())
            {
                return;
            }

            auto *slot       = m_cpu_slots[index];
            const auto job   = input(slot);
            const auto start = std::chrono::steady_clock::now();
            const auto slice = job.brain->advance(job.observation, frame.header.steps_owed, job.stimulus);
            const auto wall  = std::chrono::duration<float, std::milli>(std::chrono::steady_clock::now() - start);
            record(slot, frame, slice, wall.count());
        }
    }

    bool Engine::accept(const Frame &frame, std::size_t index)
    {
        const auto &record = frame.records[index];
        if (record.slot != 0 || (record.kind != FBT_OBSERVATION_LOOMING && record.kind != FBT_OBSERVATION_CREW && record.kind != FBT_OBSERVATION_CONTACT))
        {
            return false;
        }

        for (float value: record.values)
        {
            if (!ccm::isfinite(value))
            {
                return false;
            }
        }

        if (record.kind != FBT_OBSERVATION_LOOMING)
        {
            const float left  = record.values[FBT_CREW_LEFT_STRENGTH];
            const float right = record.values[FBT_CREW_RIGHT_STRENGTH];
            if (left < 0.0f || left > 1.0f || right < 0.0f || right > 1.0f)
            {
                return false;
            }
        }

        const float size     = record.values[FBT_LOOMING_SIZE_DEG];
        const float bearing  = record.values[FBT_LOOMING_BEARING_DEG];
        const float contrast = record.values[FBT_LOOMING_CONTRAST];
        if (size < 0.0f || size > 180.0f || bearing < -180.0f || bearing > 180.0f || contrast < 0.0f || contrast > 1.0f)
        {
            return false;
        }

        Slot *slot = index < m_active.size() ? m_active[index] : nullptr;
        if (slot == nullptr || slot->config.brain_id != record.brain_id)
        {
            const auto found =
                std::find_if(m_active.begin(), m_active.end(), [&](const Slot *candidate) { return candidate->config.brain_id == record.brain_id; });
            if (found == m_active.end())
            {
                return false;
            }

            slot = *found;
        }

        if (slot->config.body_handle != record.body_handle || slot->config.binding_version != record.binding_version || slot->observation != nullptr)
        {
            return false;
        }

        if (frame.extended)
        {
            const auto &input = frame.experiences[index];
            if (input.reward > 3 || input.punishment > 3 || input.freeze > 1)
            {
                return false;
            }

            slot->experience = {{input.left, input.right}, input.reward, input.punishment, input.freeze == 0};
        }

        slot->observation = &record;

        return true;
    }

    void Engine::publish(const fbt_command &command)
    {
        if (m_back.size() == m_command_capacity)
        {
            m_back.erase(m_back.begin());
            ++m_stats.commands_dropped;
        }

        m_back.push_back(command);
        ++m_stats.commands_published;
    }
}
