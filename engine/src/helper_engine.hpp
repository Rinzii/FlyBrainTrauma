#pragma once

#include "helper_link.hpp"
#include "runtime.hpp"

#include <cstdint>
#include <deque>
#include <memory>
#include <optional>
#include <string>
#include <vector>

namespace fbt::helper
{
    class Remote
    {
    public:
        Remote() = default;
        ~Remote();

        Remote(const Remote &)            = delete;
        Remote &operator=(const Remote &) = delete;

        void attach(const std::shared_ptr<Link> &link, std::uint64_t ticket);
        bool attached() const { return m_key != 0; }
        fbt_status decode(Snapshot &request, Bytes memory);
        fbt_status read(std::span<std::uint32_t> counts, std::uint64_t &step, std::uint32_t &steps, std::uint32_t &missed);

    private:
        std::weak_ptr<Link> m_link;
        std::uint64_t m_key = 0;
    };

    std::optional<fbt_status> correlate(
        std::uint32_t backend, const float *readings, std::uint32_t channels, std::uint32_t samples, float *matrix, std::uint32_t &used);

    class HelperEngine
    {
    public:
        explicit HelperEngine(const fbt_engine_config &config);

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
        fbt_status observe(std::uint64_t brain_id, const std::shared_ptr<activity::Capture> &trace, std::span<std::int64_t> body_ids);
        fbt_status snapshot(std::uint64_t brain_id, const std::shared_ptr<Snapshot> &request);
        fbt_status install(const std::shared_ptr<Snapshot> &request);
        fbt_status poll(const fbt_command **records, std::uint32_t *count, fbt_poll_status *status);
        fbt_status release_commands();
        bool stop(std::uint32_t timeout_ms);
        fbt_status stats(fbt_stats &reading);
        void worker_detail(char *detail, std::uint32_t capacity);
        fbt_device device();

        const std::shared_ptr<Link> &link() const { return m_link; }

    private:
        struct Member
        {
            fbt_brain_config config;
            bool muted = false;
            std::shared_ptr<Snapshot> memory = nullptr;
            std::shared_ptr<Snapshot> saving = nullptr;
        };

        void open();
        void recover();
        void rebuild();
        bool lost() const { return m_link && !m_link->alive(); }
        Message attempt(const Message &question);
        Message ask(const Message &question);
        Member &member(std::uint64_t brain_id);
        std::size_t queued(const Link::Progress &progress);

        const fbt_engine_config m_config;
        std::shared_ptr<Link> m_link;
        std::unique_ptr<Engine> m_local;
        int m_starts = 0;

        std::optional<Message> m_settings;
        std::string m_graph_path;
        std::vector<Member> m_members;

        fbt_frame_header m_header{};
        std::vector<fbt_observation> m_records;
        std::vector<fbt_experience> m_experiences;
        std::vector<fbt_command> m_front;
        std::deque<std::uint64_t> m_frames;
        bool m_begun    = false;
        bool m_extended = false;
        bool m_polled   = false;
        bool m_stopping = false;

        std::uint64_t m_submitted = 0;
        std::uint64_t m_owed      = 0;
        std::uint64_t m_refused   = 0;
        std::uint64_t m_ticket    = 0;

        std::uint64_t m_submitted_before = 0;
        std::uint64_t m_owed_before      = 0;
        std::uint64_t m_ticket_before    = 0;
    };
}
