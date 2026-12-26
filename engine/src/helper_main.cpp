#include "activity.hpp"
#include "checkpoint.hpp"
#include "helper_serve.hpp"

#include <chrono>
#include <future>
#include <memory>
#include <mutex>
#include <print>
#include <thread>
#include <unordered_map>
#include <vector>

namespace fbt::helper
{
    class Host
    {
    public:
        void take(const Message &question);

    private:
        Message start(const Message &question);
        Message answer(const Message &question);
        Message snapshot(const Message &question);
        Message install(const Message &question);
        Message observe(const Message &question);
        Message read_activity(const Message &question);
        Message shutdown(const Message &question);
        static Message decode(const Message &question, Snapshot &request);
        static Message correlate(const Message &question);

        void submit(const Message &frame);
        void save(std::uint64_t key, const std::shared_ptr<Snapshot> &request);
        void watch();
        void report();
        void post(const Message &message);

        template<typename Work>
        void respond(const Message &question, Work work);
        template<typename Work>
        void aside(Work work);

        std::unique_ptr<Engine> m_engine;
        std::unordered_map<std::uint64_t, std::shared_ptr<Snapshot>> m_loads;
        std::unordered_map<std::uint64_t, std::shared_ptr<activity::Capture>> m_captures;
        std::vector<std::future<void>> m_tasks;
        std::thread m_watcher;
        std::mutex m_sending;
        std::mutex m_order;
        std::uint64_t m_reported = 0;
    };

    void Host::take(const Message &question)
    {
        switch (question.call)
        {
            case Call::frame: submit(question); break;
            case Call::hello:
            case Call::create: respond(question, [&] { return start(question); }); break;
            case Call::shutdown: respond(question, [&] { return shutdown(question); }); break;
            case Call::correlate: aside([this, question] { respond(question, [&] { return correlate(question); }); }); break;
            case Call::decode:
                aside([this, question, request = m_loads.at(question.values[0])] { respond(question, [&] { return decode(question, *request); }); });
                break;
            case Call::forget:
                m_loads.erase(question.values[0]);
                m_captures.erase(question.values[0]);
                break;
            default:
            {
                std::lock_guard lock(m_order);
                respond(question, [&] { return answer(question); });
            }
        }
    }

    Message Host::start(const Message &question)
    {
        auto reply = question.reply();
        if (question.call == Call::hello)
        {
            reply.values[0] = FBT_BUILD_ID;
            return reply;
        }

        m_engine  = std::make_unique<Engine>(question.read<fbt_engine_config>());
        m_watcher = std::thread([this] { watch(); });
        return reply;
    }

    Message Host::answer(const Message &question)
    {
        Message reply;
        switch (question.call)
        {
            case Call::snapshot: reply = snapshot(question); break;
            case Call::install: reply = install(question); break;
            case Call::observe: reply = observe(question); break;
            case Call::read_activity: reply = read_activity(question); break;
            default: reply = serve(*m_engine, question);
        }

        report();
        return reply;
    }

    template<typename Work>
    void Host::respond(const Message &question, Work work)
    {
        try
        {
            post(work());
        }
        catch (const std::exception &error)
        {
            std::println(stderr, "FlyBrainTrauma helper: {}", error.what());
            auto failed   = question.reply();
            failed.status = FBT_INTERNAL;
            post(failed);
        }
    }

    template<typename Work>
    void Host::aside(Work work)
    {
        std::erase_if(m_tasks, [](const auto &task) { return task.wait_for(std::chrono::seconds(0)) == std::future_status::ready; });
        m_tasks.push_back(std::async(std::launch::async, std::move(work)));
    }

    void Host::post(const Message &message)
    {
        std::lock_guard lock(m_sending);
        if (!send(STDIN_FILENO, message))
        {
            _exit(0);
        }
    }

    void Host::watch()
    {
        std::uint64_t seen = 0;
        while (true)
        {
            m_engine->wait_past(seen);
            std::lock_guard lock(m_order);
            report();
            if (m_reported == seen)
            {
                return;
            }

            seen = m_reported;
        }
    }

    void Host::report()
    {
        fbt_stats stats{};
        if (m_engine->stats(stats) != FBT_OK)
        {
            char detail[512];
            m_engine->worker_detail(detail, sizeof(detail));
            std::println(stderr, "FlyBrainTrauma helper stopped while {}", detail);
            _exit(1);
        }

        const fbt_command *commands = nullptr;
        std::uint32_t count         = 0;
        fbt_poll_status status{};
        m_engine->poll(&commands, &count, &status);
        const Message finished(Call::finished, {status.newest_update_index, stats.steps_completed}, std::as_bytes(std::span(commands, count)));
        m_engine->release_commands();

        if (count > 0 || stats.steps_completed != m_reported)
        {
            m_reported = stats.steps_completed;
            post(finished);
        }
    }

    void Host::submit(const Message &frame)
    {
        const fbt_frame_header header{frame.values[0], frame.number(1), frame.number(2)};
        const auto count         = frame.number(3);
        fbt_observation *records = nullptr;
        std::uint32_t capacity   = 0;
        if (m_engine->frame_begin(header, &records, &capacity) != FBT_OK)
        {
            return;
        }

        const std::span observations(records, count);
        frame.copy_to(observations);

        fbt_experience *experiences = nullptr;
        if (frame.values[4] && m_engine->experiences(&experiences) == FBT_OK)
        {
            frame.copy_to(std::span(experiences, count), observations.size_bytes());
        }

        m_engine->frame_submit(count);
    }

    Message Host::snapshot(const Message &question)
    {
        const auto key     = question.values[1];
        const auto request = std::make_shared<Snapshot>();
        request->loading   = question.values[2] != 0;

        auto reply   = question.reply();
        reply.status = m_engine->snapshot(question.values[0], request);
        if (reply.status != FBT_OK)
        {
            return reply;
        }

        if (request->loading)
        {
            m_loads[key] = request;
        }
        else
        {
            aside([this, key, request] { save(key, request); });
        }

        return reply;
    }

    void Host::save(std::uint64_t key, const std::shared_ptr<Snapshot> &request)
    {
        while (request->status.load() == FBT_CAPACITY)
        {
            std::this_thread::sleep_for(std::chrono::milliseconds(1));
        }

        Message saved(Call::saved, {key}, request->bytes);
        saved.status = request->status.load();
        post(saved);
    }

    Message Host::decode(const Message &question, Snapshot &request)
    {
        auto reply          = question.reply();
        request.replacement = Checkpoint::restore(*request.graph, *request.wiring, request.seed, question.bytes);
        if (!request.replacement)
        {
            reply.status = FBT_BAD_ARGUMENT;
            return reply;
        }

        request.status.store(FBT_OK);
        return reply;
    }

    Message Host::install(const Message &question)
    {
        auto reply      = question.reply();
        const auto load = m_loads.find(question.values[1]);
        reply.status    = load == m_loads.end() ? FBT_BAD_HANDLE : m_engine->install(load->second);
        return reply;
    }

    Message Host::observe(const Message &question)
    {
        const auto channels = question.number(2);
        const auto capture  = std::make_shared<activity::Capture>(channels);
        std::vector<std::int64_t> body_ids(channels);

        auto reply   = question.reply();
        reply.status = m_engine->observe(question.values[0], capture, body_ids.data());
        if (reply.status == FBT_OK)
        {
            reply.add(std::span<const std::int64_t>(body_ids));
            m_captures[question.values[1]] = capture;
        }

        return reply;
    }

    Message Host::read_activity(const Message &question)
    {
        std::vector<std::uint32_t> counts(question.number(1));
        std::uint64_t step   = 0;
        std::uint32_t steps  = 0;
        std::uint32_t missed = 0;

        auto reply   = question.reply();
        reply.status = m_captures.at(question.values[0])->read(counts, step, steps, missed);
        reply.values = {step, steps, missed};
        reply.add(std::span<const std::uint32_t>(counts));
        return reply;
    }

    Message Host::correlate(const Message &question)
    {
        const auto channels = question.number(1);
        const auto samples  = question.number(2);
        std::vector<float> readings(question.bytes.size() / sizeof(float));
        std::vector<float> matrix(static_cast<std::size_t>(channels) * channels);
        question.copy_to(std::span(readings));

        std::uint32_t used = 0;
        auto reply         = question.reply();
        reply.status       = activity::correlate(question.number(0), readings.data(), channels, samples, matrix.data(), used);
        reply.values[0]    = used;
        reply.add(std::span<const float>(matrix));
        return reply;
    }

    Message Host::shutdown(const Message &question)
    {
        auto reply = question.reply();
        if (!m_engine->stop(question.number(0)))
        {
            reply.status = FBT_WRONG_STATE;
            return reply;
        }

        if (m_watcher.joinable())
        {
            m_watcher.join();
        }

        m_tasks.clear();
        return reply;
    }
}

int main()
{
    fbt::helper::Host host;
    fbt::helper::Message question;
    while (fbt::helper::receive(STDIN_FILENO, question))
    {
        host.take(question);
    }

    _exit(0);
}
