#include "helper_link.hpp"

#include <csignal>
#include <dlfcn.h>
#include <fcntl.h>
#include <filesystem>
#include <optional>
#include <spawn.h>
#include <sys/socket.h>
#include <sys/stat.h>
#include <sys/wait.h>

extern char **environ;

namespace fbt::helper
{
    namespace
    {
        constexpr int socket_bytes = 1 << 20;

        std::mutex newest_mutex;
        std::weak_ptr<Link> newest_link;

        std::string beside_this_library()
        {
            Dl_info info{};
            if (!dladdr(reinterpret_cast<const void *>(&beside_this_library), &info))
            {
                return {};
            }

            return std::filesystem::path(info.dli_fname).replace_filename("fbt_helper").string();
        }

        std::optional<pid_t> spawn(std::string program, int socket)
        {
            if (access(program.c_str(), X_OK) != 0 && chmod(program.c_str(), 0755) != 0)
            {
                return std::nullopt;
            }

            posix_spawn_file_actions_t files;
            posix_spawnattr_t attributes;
            posix_spawn_file_actions_init(&files);
            posix_spawnattr_init(&attributes);
            posix_spawn_file_actions_adddup2(&files, socket, STDIN_FILENO);
            posix_spawn_file_actions_addinherit_np(&files, STDOUT_FILENO);
            posix_spawn_file_actions_addinherit_np(&files, STDERR_FILENO);
            posix_spawnattr_setflags(&attributes, POSIX_SPAWN_CLOEXEC_DEFAULT | POSIX_SPAWN_SETPGROUP);

            char *arguments[] = {program.data(), nullptr};
            pid_t process     = 0;
            const int failed  = posix_spawn(&process, program.c_str(), &files, &attributes, arguments, environ);
            posix_spawnattr_destroy(&attributes);
            posix_spawn_file_actions_destroy(&files);

            return failed ? std::nullopt : std::optional(process);
        }

        void reap(pid_t process)
        {
            for (int i = 0; i < 1000; ++i)
            {
                if (waitpid(process, nullptr, WNOHANG) != 0)
                {
                    return;
                }

                std::this_thread::sleep_for(std::chrono::milliseconds(1));
            }

            kill(process, SIGKILL);
            waitpid(process, nullptr, 0);
        }

        bool replaces_brain(Call call)
        {
            return call == Call::release_brain || call == Call::reset || call == Call::reset_all || call == Call::install || call == Call::restore;
        }
    }

    std::string &Link::program()
    {
        static std::string path = beside_this_library();
        return path;
    }

    std::shared_ptr<Link> Link::start(std::size_t command_capacity)
    {
        int ends[2];
        if (socketpair(AF_UNIX, SOCK_STREAM, 0, ends) != 0)
        {
            return nullptr;
        }

        for (const int end: ends)
        {
            const int on = 1;
            fcntl(end, F_SETFD, FD_CLOEXEC);
            setsockopt(end, SOL_SOCKET, SO_NOSIGPIPE, &on, sizeof(on));
            setsockopt(end, SOL_SOCKET, SO_SNDBUF, &socket_bytes, sizeof(socket_bytes));
            setsockopt(end, SOL_SOCKET, SO_RCVBUF, &socket_bytes, sizeof(socket_bytes));
        }

        const auto process = spawn(program(), ends[1]);
        close(ends[1]);
        if (!process)
        {
            close(ends[0]);
            return nullptr;
        }

        const std::shared_ptr<Link> link(new Link(ends[0], *process, command_capacity));
        const auto hello = link->ask(Message(Call::hello), std::chrono::seconds(10));
        if (hello.status != FBT_OK || hello.values[0] != fbt_build_id())
        {
            return nullptr;
        }

        std::lock_guard lock(newest_mutex);
        newest_link = link;
        return link;
    }

    std::shared_ptr<Link> Link::newest()
    {
        std::lock_guard lock(newest_mutex);
        return newest_link.lock();
    }

    Link::Link(int socket, pid_t process, std::size_t command_capacity) : m_socket(socket), m_process(process), m_command_capacity(command_capacity)
    {
        m_listener = std::thread([this] { listen(); });
    }

    Link::~Link()
    {
        ::shutdown(m_socket, SHUT_RDWR);
        m_listener.join();
        close(m_socket);
        reap(m_process);
    }

    template<typename Ready>
    void Link::wait_until(std::unique_lock<std::mutex> &lock, std::chrono::milliseconds patience, Ready ready)
    {
        if (!m_changed.wait_for(lock, patience, [&] { return !m_alive || ready(); }))
        {
            kill(m_process, SIGKILL);
            m_changed.wait(lock, [&] { return !m_alive; });
        }
    }

    Message Link::ask(Message question, std::chrono::milliseconds patience)
    {
        {
            std::lock_guard lock(m_mutex);
            question.ticket = ++m_tickets;
        }

        tell(question);

        std::unique_lock lock(m_mutex);
        wait_until(lock, patience, [&] { return m_answers.contains(question.ticket); });
        if (auto answer = m_answers.extract(question.ticket))
        {
            return std::move(answer.mapped());
        }

        Message lost(question.call);
        lost.status = FBT_INTERNAL;
        return lost;
    }

    void Link::tell(const Message &message)
    {
        std::lock_guard lock(m_writing);
        if (m_alive && !send(m_socket, message))
        {
            ::shutdown(m_socket, SHUT_RDWR);
        }
    }

    Link::Progress Link::progress()
    {
        std::lock_guard lock(m_mutex);
        return m_progress;
    }

    Link::Progress Link::collect(std::vector<fbt_command> &commands)
    {
        std::lock_guard lock(m_mutex);
        commands.clear();
        commands.swap(m_commands);
        return m_progress;
    }

    void Link::wait_for(std::uint64_t steps, std::chrono::milliseconds patience)
    {
        std::unique_lock lock(m_mutex);
        wait_until(lock, patience, [&] { return m_progress.steps_completed >= steps; });
    }

    void Link::expect(std::uint64_t key, const std::shared_ptr<Snapshot> &save)
    {
        std::lock_guard lock(m_mutex);
        m_saves[key] = save;
    }

    void Link::forget(std::uint64_t key)
    {
        {
            std::lock_guard lock(m_mutex);
            m_saves.erase(key);
        }

        tell(Message(Call::forget, {key}));
    }

    void Link::listen()
    {
        Message message;
        while (receive(m_socket, message))
        {
            std::lock_guard lock(m_mutex);
            take(message);
            m_changed.notify_all();
        }

        std::lock_guard lock(m_mutex);
        m_alive = false;
        for (const auto &[key, save]: m_saves)
        {
            save->status.store(FBT_INTERNAL);
        }

        m_changed.notify_all();
    }

    void Link::take(Message &message)
    {
        if (message.call == Call::finished)
        {
            finished(message);
            return;
        }

        if (message.call == Call::saved)
        {
            if (const auto save = m_saves.extract(message.values[0]))
            {
                save.mapped()->bytes = std::move(message.bytes);
                save.mapped()->status.store(message.status);
            }

            return;
        }

        if (message.status == FBT_OK && replaces_brain(message.call))
        {
            std::erase_if(m_commands, [&](const auto &command) { return message.call == Call::reset_all || command.brain_id == message.values[0]; });
        }

        m_answers.emplace(message.ticket, std::move(message));
    }

    void Link::finished(const Message &message)
    {
        const auto held = m_commands.size();
        m_commands.resize(held + message.bytes.size() / sizeof(fbt_command));
        message.copy_to(std::span(m_commands).subspan(held));

        const auto excess = m_commands.size() > m_command_capacity ? m_commands.size() - m_command_capacity : 0;
        m_commands.erase(m_commands.begin(), m_commands.begin() + static_cast<std::ptrdiff_t>(excess));
        m_progress = {message.values[0], message.values[1], m_progress.dropped + excess};
    }
}
