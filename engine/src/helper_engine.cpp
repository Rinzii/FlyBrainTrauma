#include "helper_engine.hpp"
#include "helper_serve.hpp"

#include <ccmath/math/basic/min.hpp>

#include <algorithm>
#include <print>

namespace fbt::helper
{
    namespace
    {
        constexpr int most_starts = 3;

        bool holds_memory(const std::shared_ptr<Snapshot> &snapshot)
        {
            return snapshot && snapshot->status.load() != FBT_CAPACITY && snapshot->status.load() != FBT_INTERNAL && !snapshot->bytes.empty();
        }
    }

    Remote::~Remote()
    {
        if (const auto link = m_link.lock())
        {
            link->forget(m_key);
        }
    }

    void Remote::attach(const std::shared_ptr<Link> &link, std::uint64_t ticket)
    {
        if (link)
        {
            m_link = link;
            m_key  = ticket;
        }
    }

    fbt_status Remote::decode(Snapshot &request, Bytes memory)
    {
        const auto link = m_link.lock();
        if (link && link->alive())
        {
            const auto status = link->ask(Message(Call::decode, {m_key}, memory)).status;
            if (status != FBT_OK && link->alive())
            {
                return status;
            }
        }

        // We may have to restore these bytes if the helper restarts before install.
        request.bytes.assign(memory.begin(), memory.end());
        request.status.store(FBT_OK);
        return FBT_OK;
    }

    fbt_status Remote::read(std::span<std::uint32_t> counts, std::uint64_t &step, std::uint32_t &steps, std::uint32_t &missed)
    {
        const auto link = m_link.lock();
        if (!link)
        {
            return FBT_WRONG_STATE;
        }

        const auto answer = link->ask(Message(Call::read_activity, {m_key, counts.size()}));
        if (!link->alive())
        {
            return FBT_WRONG_STATE;
        }

        if (answer.status == FBT_OK)
        {
            answer.copy_to(counts);
            step   = answer.values[0];
            steps  = answer.number(1);
            missed = answer.number(2);
        }

        return answer.status;
    }

    std::optional<fbt_status> correlate(
        std::uint32_t backend, const float *readings, std::uint32_t channels, std::uint32_t samples, float *matrix, std::uint32_t &used)
    {
        const auto link = Link::newest();
        if (!link || channels > 1024 || samples > 4096)
        {
            return std::nullopt;
        }

        const std::span rows(readings, static_cast<std::size_t>(channels) * samples);
        const auto answer = link->ask(Message(Call::correlate, {backend, channels, samples}, std::as_bytes(rows)));
        if (!link->alive())
        {
            return std::nullopt;
        }

        if (answer.status == FBT_OK)
        {
            answer.copy_to(std::span(matrix, static_cast<std::size_t>(channels) * channels));
            used = answer.number(0);
        }

        return answer.status;
    }

    HelperEngine::HelperEngine(const fbt_engine_config &config) : m_config(config), m_records(config.records_per_frame), m_experiences(config.records_per_frame)
    {
        open();
    }

    void HelperEngine::open()
    {
        m_link.reset();
        if (m_starts++ < most_starts)
        {
            m_link = Link::start(m_config.command_capacity);
        }

        const Message create(Call::create, {}, std::as_bytes(std::span(&m_config, 1)));
        if (!m_link || m_link->ask(create).status != FBT_OK)
        {
            m_link.reset();
            m_local = std::make_unique<Engine>(m_config);
        }
    }

    void HelperEngine::recover()
    {
        while (lost())
        {
            std::println(stderr, "FlyBrainTrauma lost its brain helper. Rebuilding {} brains.", m_members.size());
            m_submitted_before = m_submitted;
            m_owed_before      = m_owed;
            m_ticket_before    = m_ticket;
            m_frames.clear();

            open();
            rebuild();
        }
    }

    void HelperEngine::rebuild()
    {
        if (m_settings)
        {
            attempt(*m_settings);
        }

        if (!m_graph_path.empty())
        {
            attempt(Message(Call::load_graph, {}, std::as_bytes(std::span(m_graph_path))));
        }

        for (const auto &[config, muted, memory, saving]: m_members)
        {
            attempt(Message(Call::create_brain, {}, std::as_bytes(std::span(&config, 1))));
            attempt(Message(Call::mute, {config.brain_id, muted}));

            const auto &latest = holds_memory(saving) ? saving : memory;
            if (holds_memory(latest))
            {
                attempt(Message(Call::restore, {config.brain_id}, latest->bytes));
            }
        }
    }

    Message HelperEngine::attempt(const Message &question) { return m_local ? serve(*m_local, question) : m_link->ask(question); }

    Message HelperEngine::ask(const Message &question)
    {
        Message answer;
        do
        {
            recover();
            answer = attempt(question);
        }
        while (lost());

        return answer;
    }

    HelperEngine::Member &HelperEngine::member(std::uint64_t brain_id)
    {
        return *std::ranges::find(m_members, brain_id, [](const Member &member) { return member.config.brain_id; });
    }

    fbt_status HelperEngine::configure(
        std::uint32_t backend, std::uint32_t workers, std::uint32_t threads, std::uint32_t reserve, std::uint32_t gpu_limit, std::uint64_t *ticket)
    {
        const Message settings(Call::configure, {backend, workers, threads, reserve, gpu_limit});
        auto question      = settings;
        question.values[5] = ticket != nullptr;

        const auto answer = ask(question);
        if (answer.status != FBT_OK)
        {
            return answer.status;
        }

        m_settings = settings;
        if (ticket)
        {
            m_ticket = m_ticket_before + answer.values[0];
            *ticket  = m_ticket;
        }

        return FBT_OK;
    }

    fbt_schedule HelperEngine::schedule()
    {
        auto reading = ask(Message(Call::schedule)).read<fbt_schedule>();
        reading.applied += m_ticket_before;
        reading.rejected += reading.rejected ? m_ticket_before : 0;
        return reading;
    }

    fbt_status HelperEngine::load_graph(const char *utf8_path)
    {
        const std::string path = utf8_path;
        const auto status      = ask(Message(Call::load_graph, {}, std::as_bytes(std::span(path)))).status;
        if (status == FBT_OK)
        {
            m_graph_path = path;
        }

        return status;
    }

    fbt_status HelperEngine::create_brain(const fbt_brain_config &config)
    {
        const auto status = ask(Message(Call::create_brain, {}, std::as_bytes(std::span(&config, 1)))).status;
        if (status == FBT_OK)
        {
            m_members.push_back({config});
        }

        return status;
    }

    fbt_status HelperEngine::release_brain(std::uint64_t brain_id)
    {
        const auto status = ask(Message(Call::release_brain, {brain_id})).status;
        if (status == FBT_OK)
        {
            std::erase_if(m_members, [&](const Member &member) { return member.config.brain_id == brain_id; });
        }

        return status;
    }

    fbt_status HelperEngine::reset(std::optional<std::uint64_t> brain_id)
    {
        if (m_begun || m_polled)
        {
            return FBT_WRONG_STATE;
        }

        const auto status = ask(brain_id ? Message(Call::reset, {*brain_id}) : Message(Call::reset_all)).status;
        if (status != FBT_OK)
        {
            return status;
        }

        for (auto &member: m_members)
        {
            if (!brain_id || member.config.brain_id == *brain_id)
            {
                member.memory = nullptr;
                member.saving = nullptr;
            }
        }

        return FBT_OK;
    }

    fbt_status HelperEngine::mute(std::uint64_t brain_id, bool muted)
    {
        const auto status = ask(Message(Call::mute, {brain_id, muted})).status;
        if (status == FBT_OK)
        {
            member(brain_id).muted = muted;
        }

        return status;
    }

    fbt_status HelperEngine::rouse(std::uint64_t brain_id) { return ask(Message(Call::rouse, {brain_id})).status; }

    std::size_t HelperEngine::queued(const Link::Progress &progress)
    {
        const auto done = m_owed_before + progress.steps_completed;
        while (!m_frames.empty() && m_frames.front() <= done)
        {
            m_frames.pop_front();
        }

        return m_frames.size();
    }

    fbt_status HelperEngine::frame_begin(const fbt_frame_header &header, fbt_observation **records, std::uint32_t *capacity, bool wait)
    {
        if (header.steps_owed == 0 || header.steps_owed > FBT_MAX_STEPS_PER_FRAME || header.steps_owed % FBT_STEPS_PER_WINDOW != 0)
        {
            return FBT_BAD_ARGUMENT;
        }

        if (m_begun || m_stopping)
        {
            return FBT_WRONG_STATE;
        }

        recover();
        if (m_local)
        {
            return m_local->frame_begin(header, records, capacity, wait);
        }

        if (queued(m_link->progress()) >= m_config.frame_capacity)
        {
            if (!wait)
            {
                ++m_refused;
                return FBT_CAPACITY;
            }

            m_link->wait_for(m_frames.front() - m_owed_before);
        }

        m_header   = header;
        m_begun    = true;
        m_extended = false;
        *records   = m_records.data();
        *capacity  = m_config.records_per_frame;
        return FBT_OK;
    }

    fbt_status HelperEngine::experiences(fbt_experience **records)
    {
        if (m_local && !m_begun)
        {
            return m_local->experiences(records);
        }

        if (!m_begun || m_stopping)
        {
            return FBT_WRONG_STATE;
        }

        if (!m_extended)
        {
            std::ranges::fill(m_experiences, fbt_experience{});
            m_extended = true;
        }

        *records = m_experiences.data();
        return FBT_OK;
    }

    fbt_status HelperEngine::frame_submit(std::uint32_t count)
    {
        if (m_local && !m_begun)
        {
            return m_local->frame_submit(count);
        }

        if (!m_begun || m_stopping)
        {
            return FBT_WRONG_STATE;
        }

        m_begun = false;
        if (count > m_records.size())
        {
            return FBT_BAD_ARGUMENT;
        }

        ++m_submitted;
        m_owed += m_header.steps_owed;
        if (m_local)
        {
            m_submitted_before = m_submitted;
            m_owed_before      = m_owed;
            return FBT_OK;
        }

        Message frame(Call::frame, {m_header.update_index, m_header.round_epoch, m_header.steps_owed, count, m_extended});
        frame.add(std::span<const fbt_observation>(m_records.data(), count));
        if (m_extended)
        {
            frame.add(std::span<const fbt_experience>(m_experiences.data(), count));
        }

        m_link->tell(frame);
        m_frames.push_back(m_owed);
        return FBT_OK;
    }

    fbt_status HelperEngine::poll(const fbt_command **records, std::uint32_t *count, fbt_poll_status *status)
    {
        if (m_polled)
        {
            return FBT_WRONG_STATE;
        }

        recover();
        if (m_local)
        {
            return m_local->poll(records, count, status);
        }

        const auto progress = m_link->collect(m_front);
        m_polled            = true;
        *records            = m_front.data();
        *count              = static_cast<std::uint32_t>(m_front.size());
        *status             = {progress.newest_update, m_owed - m_owed_before - progress.steps_completed, m_refused, static_cast<std::uint32_t>(queued(progress)), 0};
        return FBT_OK;
    }

    fbt_status HelperEngine::release_commands()
    {
        if (m_local && !m_polled)
        {
            return m_local->release_commands();
        }

        if (!m_polled)
        {
            return FBT_WRONG_STATE;
        }

        m_front.clear();
        m_polled = false;
        return FBT_OK;
    }

    fbt_status HelperEngine::memory(std::uint64_t brain_id, fbt_memory *reading)
    {
        const auto answer = ask(Message(Call::memory, {brain_id}));
        if (answer.status == FBT_OK)
        {
            *reading = answer.read<fbt_memory>();
        }

        return answer.status;
    }

    fbt_status HelperEngine::observe(std::uint64_t brain_id, const std::shared_ptr<activity::Capture> &trace, std::span<std::int64_t> body_ids)
    {
        Message answer;
        do
        {
            recover();
            if (m_local)
            {
                return m_local->observe(brain_id, trace, body_ids.data());
            }

            answer = m_link->ask(Message(Call::observe, {brain_id, trace->ticket, body_ids.size()}));
        }
        while (lost());

        if (answer.status == FBT_OK)
        {
            answer.copy_to(body_ids);
        }

        return answer.status;
    }

    fbt_status HelperEngine::snapshot(std::uint64_t brain_id, const std::shared_ptr<Snapshot> &request)
    {
        if (m_begun)
        {
            return FBT_WRONG_STATE;
        }

        Message answer;
        do
        {
            recover();
            request->status.store(FBT_CAPACITY);
            if (m_local)
            {
                return m_local->snapshot(brain_id, request);
            }

            if (!request->loading)
            {
                m_link->expect(request->ticket, request);
            }

            answer = m_link->ask(Message(Call::snapshot, {brain_id, request->ticket, request->loading}));
        }
        while (lost());

        if (answer.status != FBT_OK)
        {
            m_link->forget(request->ticket);
            return answer.status;
        }

        request->identity = std::make_shared<const std::uint64_t>(brain_id);
        if (!request->loading)
        {
            auto &owner = member(brain_id);
            if (holds_memory(owner.saving))
            {
                owner.memory = owner.saving;
            }

            owner.saving = request;
        }

        return FBT_OK;
    }

    fbt_status HelperEngine::install(const std::shared_ptr<Snapshot> &request)
    {
        if (m_begun || m_polled || !request->loading || request->status.load() != FBT_OK)
        {
            return FBT_WRONG_STATE;
        }

        if (request->replacement)
        {
            return m_local->install(request);
        }

        const auto brain_id = *request->identity;
        auto status         = m_local ? FBT_BAD_HANDLE : ask(Message(Call::install, {brain_id, request->ticket})).status;
        if (status == FBT_BAD_HANDLE)
        {
            status = ask(Message(Call::restore, {brain_id}, request->bytes)).status;
        }

        if (status == FBT_OK)
        {
            request->status.store(FBT_WRONG_STATE);
            member(brain_id).memory = request;
            member(brain_id).saving = nullptr;
        }

        return status;
    }

    bool HelperEngine::stop(std::uint32_t timeout_ms)
    {
        m_stopping = true;
        if (m_local)
        {
            return m_local->stop(timeout_ms);
        }

        const auto patience = std::chrono::milliseconds(timeout_ms) + std::chrono::minutes(1);
        return m_link->ask(Message(Call::shutdown, {timeout_ms}), patience).status != FBT_WRONG_STATE;
    }

    fbt_status HelperEngine::stats(fbt_stats &reading)
    {
        const auto answer = ask(Message(Call::stats));
        reading           = answer.read<fbt_stats>();
        reading.frames_submitted += m_submitted_before;
        reading.frames_refused += m_refused;
        reading.steps_owed += m_owed_before;
        reading.steps_completed += m_owed_before;
        reading.commands_dropped += m_link ? m_link->progress().dropped : 0;
        return answer.status;
    }

    void HelperEngine::worker_detail(char *detail, std::uint32_t capacity)
    {
        const auto answer = ask(Message(Call::worker_detail, {capacity}));
        detail[0]         = '\0';
        answer.copy_to(std::span(detail, ccm::min<std::size_t>(capacity, answer.bytes.size())));
    }

    fbt_device HelperEngine::device() { return ask(Message(Call::device)).read<fbt_device>(); }
}
