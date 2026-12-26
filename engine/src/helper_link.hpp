#pragma once

#include "helper_wire.hpp"
#include "runtime.hpp"

#include <atomic>
#include <chrono>
#include <condition_variable>
#include <memory>
#include <mutex>
#include <string>
#include <thread>
#include <unordered_map>
#include <vector>

namespace fbt::helper
{
    class Link
    {
    public:
        struct Progress
        {
            std::uint64_t newest_update   = 0;
            std::uint64_t steps_completed = 0;
            std::uint64_t dropped         = 0;
        };

        static std::string &program();
        static std::shared_ptr<Link> start(std::size_t command_capacity);
        static std::shared_ptr<Link> newest();

        ~Link();

        Link(const Link &)            = delete;
        Link &operator=(const Link &) = delete;

        bool alive() const { return m_alive.load(); }
        pid_t process() const { return m_process; }

        Message ask(Message question, std::chrono::milliseconds patience = std::chrono::minutes(1));
        void tell(const Message &message);

        Progress progress();
        Progress collect(std::vector<fbt_command> &commands);
        void wait_for(std::uint64_t steps, std::chrono::milliseconds patience = std::chrono::minutes(1));
        void expect(std::uint64_t key, const std::shared_ptr<Snapshot> &save);
        void forget(std::uint64_t key);

    private:
        Link(int socket, pid_t process, std::size_t command_capacity);

        template<typename Ready>
        void wait_until(std::unique_lock<std::mutex> &lock, std::chrono::milliseconds patience, Ready ready);
        void listen();
        void take(Message &message);
        void finished(const Message &message);

        const int m_socket;
        const pid_t m_process;
        const std::size_t m_command_capacity;
        std::atomic<bool> m_alive{true};
        std::mutex m_writing;
        std::mutex m_mutex;
        std::condition_variable m_changed;
        std::uint64_t m_tickets = 0;
        std::unordered_map<std::uint64_t, Message> m_answers;
        std::unordered_map<std::uint64_t, std::shared_ptr<Snapshot>> m_saves;
        std::vector<fbt_command> m_commands;
        Progress m_progress;
        std::thread m_listener;
    };
}
