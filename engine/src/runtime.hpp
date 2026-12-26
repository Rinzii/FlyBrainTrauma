#pragma once

#include "activity.hpp"
#include "brain.hpp"
#include "fbt.h"
#include "gpu_batch.hpp"
#include "graph.hpp"
#include "host_budget.hpp"
#include "ticket.hpp"

#include <atomic>
#include <chrono>
#include <condition_variable>
#include <cstdint>
#include <deque>
#include <exception>
#include <memory>
#include <mutex>
#include <optional>
#include <thread>
#include <vector>

namespace fbt
{
    struct Snapshot
    {
        std::shared_ptr<const Graph> graph;
        std::shared_ptr<const BrainWiring> wiring;
        std::shared_ptr<const std::uint64_t> identity;
        std::uint64_t seed = 0;
        std::atomic<fbt_status> status{FBT_CAPACITY};
        std::vector<std::byte> bytes;
        std::unique_ptr<Brain> replacement;
        bool loading = false;
        const std::uint64_t ticket = next_ticket();
    };

    class Engine
    {
    public:
        explicit Engine(const fbt_engine_config &config);
        ~Engine();

        Engine(const Engine &)            = delete;
        Engine &operator=(const Engine &) = delete;

        fbt_status configure(std::uint32_t backend, std::uint32_t workers, std::uint32_t threads, std::uint32_t reserve, std::uint32_t gpu_limit = 512,
            std::uint64_t *ticket = nullptr);
        fbt_schedule schedule();
        fbt_status load_graph(const char *utf8_path);
        fbt_status create_brain(const fbt_brain_config &config);
        fbt_status release_brain(std::uint64_t brain_id);
        fbt_status reset(std::optional<std::uint64_t> brain_id);
        fbt_status mute(std::uint64_t brain_id, bool muted);
        fbt_status rouse(std::uint64_t brain_id);
        fbt_status frame_begin(const fbt_frame_header &header, fbt_observation **records, std::uint32_t *capacity, bool wait = false);
        fbt_status frame_submit(std::uint32_t count);
        fbt_status experiences(fbt_experience **records);
        fbt_status memory(std::uint64_t brain_id, fbt_memory *reading);
        fbt_status observe(std::uint64_t brain_id, const std::shared_ptr<activity::Capture> &trace, std::int64_t *body_ids);
        fbt_status snapshot(std::uint64_t brain_id, const std::shared_ptr<Snapshot> &request);
        fbt_status install(const std::shared_ptr<Snapshot> &request);
        fbt_status poll(const fbt_command **records, std::uint32_t *count, fbt_poll_status *status);
        fbt_status release_commands();
        bool stop(std::uint32_t timeout_ms);
        void wait_past(std::uint64_t steps);
        fbt_status stats(fbt_stats &reading);
        void worker_detail(char *detail, std::uint32_t capacity);
        fbt_device device();

    private:
        struct Compute
        {
            std::uint32_t backend;
            std::uint32_t workers;
            std::uint32_t threads;
            std::uint32_t reserve = 0;
            std::uint32_t gpu_limit = 512;
            std::uint64_t ticket    = 0;
        };

        struct Slot
        {
            fbt_brain_config config{};
            std::unique_ptr<Brain> brain;
            gpu::Resident resident;
            std::weak_ptr<activity::Capture> trace;
            void end_trace();
            ~Slot() { end_trace(); }

            bool slice_muted            = false;

            // We read both flags without holding m_mutex when preparing a slice.
            std::atomic<bool> muted{false};
            std::atomic<bool> roused{false};

            bool released                      = false;
            std::uint64_t first_step           = 0;
            std::uint64_t sequence             = 0;
            const fbt_observation *observation = nullptr;
            fbt_command command{};
            fbt_memory memory{};
            Experience experience{};
            std::shared_ptr<const std::uint64_t> identity;
            std::size_t pending = 0;
            bool replacing      = false;
        };

        struct Transfer
        {
            std::uint64_t boundary;
            Slot *slot;
            std::shared_ptr<Snapshot> request;
        };

        struct Frame
        {
            fbt_frame_header header{};
            std::vector<fbt_observation> records;
            std::vector<fbt_experience> experiences;
            bool extended       = false;
            std::uint32_t count = 0;
        };

        std::unique_ptr<Slot> make_slot(const fbt_brain_config &config);
        static fbt_device cpu_device(Compute settings);
        void reconfigure(std::unique_lock<std::mutex> &lock, Compute next, bool limited = false);
        void work();
        void process(const Frame &frame);
        void partition();
        void dispatch(const Frame &frame);
        void assist(std::uint64_t generation, std::size_t index);
        void run_slices(const Frame &frame);
        static gpu::Slice input(Slot *slot);
        static void record(Slot *slot, const Frame &frame, const BrainSlice &slice, float wall_ms);
        bool accept(const Frame &frame, std::size_t index);
        void publish(const fbt_command &command);
        void transfer(std::unique_lock<std::mutex> &lock);
        static void update_memory(Slot *slot);

        const std::size_t m_command_capacity;
        Compute m_compute;
        std::optional<Compute> m_pending;
        HostBudget m_budget;
        std::size_t m_limited_at = 0;
        bool m_switching = false;
        std::shared_ptr<const Graph> m_graph;
        std::shared_ptr<const BrainWiring> m_wiring;
        std::atomic<const char *> m_stage{"idle"};
        std::unique_ptr<gpu::Batch> m_gpu;
        std::vector<gpu::Slice> m_jobs;
        std::vector<Slot *> m_cpu_slots;
        std::vector<Slot *> m_gpu_slots;
        std::uint64_t m_ticket = 0;
        fbt_schedule m_schedule{};
        fbt_schedule m_frame_cost{};
        std::chrono::steady_clock::time_point m_first_cpu;
        std::chrono::steady_clock::time_point m_last_cpu;
        std::deque<Transfer> m_transfers;

        // m_mutex protects the ring indices. The caller can fill the tail while the worker reads the head.
        std::mutex m_mutex;
        std::condition_variable m_wake;
        std::condition_variable m_idle;
        std::condition_variable m_space;
        std::condition_variable m_exited_signal;
        std::condition_variable m_progress;
        std::vector<Frame> m_frames;
        std::size_t m_head = 0;
        std::size_t m_size = 0;
        bool m_begun       = false;
        bool m_released    = false;
        std::vector<std::unique_ptr<Slot>> m_slots;
        std::vector<fbt_command> m_front;
        std::vector<fbt_command> m_back;
        bool m_polled   = false;
        bool m_stopping = false;
        bool m_exited   = false;
        std::exception_ptr m_worker_error;
        std::exception_ptr m_setup_error;
        fbt_stats m_stats{};
        fbt_device m_device{};
        fbt_device m_measurement{};
        std::uint64_t m_newest_update = 0;

        std::condition_variable m_dispatch;
        std::condition_variable m_finished;
        std::vector<std::thread> m_helpers;
        std::uint64_t m_generation = 0;
        std::size_t m_running      = 0;
        std::size_t m_participants = 0;
        bool m_done                = false;
        std::atomic<std::size_t> m_next{0};
        std::vector<Slot *> m_active;

        // Worker thread only.
        std::vector<std::unique_ptr<Slot>> m_retired;
        std::uint64_t m_rejected = 0;

        std::thread m_worker;
    };
}
