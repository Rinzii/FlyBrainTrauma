#pragma once

#include "fbt.h"

#include <array>
#include <cerrno>
#include <cstddef>
#include <cstdint>
#include <cstring>
#include <span>
#include <unistd.h>
#include <vector>

namespace fbt::helper
{
    enum class Call : std::uint32_t
    {
        hello,
        create,
        configure,
        schedule,
        load_graph,
        create_brain,
        release_brain,
        reset,
        reset_all,
        rouse,
        mute,
        frame,
        finished,
        memory,
        device,
        stats,
        worker_detail,
        snapshot,
        saved,
        decode,
        install,
        restore,
        observe,
        read_activity,
        correlate,
        forget,
        shutdown,
    };

    using Values = std::array<std::uint64_t, 6>;
    using Bytes  = std::span<const std::byte>;

    struct Header
    {
        Call call            = Call::hello;
        fbt_status status    = FBT_OK;
        std::uint64_t ticket = 0;
        Values values{};
        std::uint64_t size = 0;
    };

    struct Message : Header
    {
        Message() = default;
        explicit Message(Call what, const Values &numbers = {}, Bytes payload = {}) : Header{what, FBT_OK, 0, numbers, 0}, bytes(payload.begin(), payload.end())
        {
        }

        Message reply() const
        {
            Message answer(call, values);
            answer.ticket = ticket;
            return answer;
        }

        std::uint32_t number(std::size_t index) const { return static_cast<std::uint32_t>(values[index]); }

        template<typename Record>
        void add(std::span<const Record> records)
        {
            const auto raw = std::as_bytes(records);
            bytes.insert(bytes.end(), raw.begin(), raw.end());
        }

        template<typename Record>
        void copy_to(std::span<Record> records, std::size_t offset = 0) const
        {
            std::memcpy(records.data(), bytes.data() + offset, records.size_bytes());
        }

        template<typename Record>
        Record read() const
        {
            Record record{};
            if (bytes.size() == sizeof(Record))
            {
                copy_to(std::span(&record, 1));
            }

            return record;
        }

        std::vector<std::byte> bytes;
    };

    inline bool send(int socket, const Message &message)
    {
        Header header = message;
        header.size   = message.bytes.size();
        std::vector<std::byte> packet(sizeof(Header) + message.bytes.size());
        std::memcpy(packet.data(), &header, sizeof(Header));
        std::memcpy(packet.data() + sizeof(Header), message.bytes.data(), message.bytes.size());

        Bytes left = packet;
        while (!left.empty())
        {
            const auto sent = write(socket, left.data(), left.size());
            if (sent > 0)
            {
                left = left.subspan(static_cast<std::size_t>(sent));
            }
            else if (errno != EINTR)
            {
                return false;
            }
        }

        return true;
    }

    inline bool fill(int socket, std::span<std::byte> bytes)
    {
        while (!bytes.empty())
        {
            const auto got = read(socket, bytes.data(), bytes.size());
            if (got > 0)
            {
                bytes = bytes.subspan(static_cast<std::size_t>(got));
            }
            else if (got == 0 || errno != EINTR)
            {
                return false;
            }
        }

        return true;
    }

    inline bool receive(int socket, Message &message)
    {
        Header &header = message;
        if (!fill(socket, std::as_writable_bytes(std::span(&header, 1))))
        {
            return false;
        }

        message.bytes.resize(header.size);
        return fill(socket, message.bytes);
    }
}
