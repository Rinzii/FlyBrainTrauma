#include "helper_serve.hpp"
#include "checkpoint.hpp"

#include <string>

namespace fbt::helper
{
    namespace
    {
        fbt_status restore(Engine &engine, std::uint64_t brain_id, Bytes memory)
        {
            const auto request = std::make_shared<Snapshot>();
            request->loading   = true;
            if (const auto status = engine.snapshot(brain_id, request); status != FBT_OK)
            {
                return status;
            }

            request->replacement = Checkpoint::restore(*request->graph, *request->wiring, request->seed, memory);
            if (!request->replacement)
            {
                return FBT_BAD_ARGUMENT;
            }

            request->status.store(FBT_OK);
            return engine.install(request);
        }

        template<typename Record>
        void attach(Message &answer, const Record &record)
        {
            answer.add(std::span<const Record>(&record, 1));
        }
    }

    Message serve(Engine &engine, const Message &question)
    {
        auto answer   = question.reply();
        const auto id = question.values[0];

        switch (question.call)
        {
            case Call::configure:
                answer.status = engine.configure(question.number(0),
                    question.number(1),
                    question.number(2),
                    question.number(3),
                    question.number(4),
                    question.values[5] ? &answer.values[0] : nullptr);
                break;
            case Call::schedule: attach(answer, engine.schedule()); break;
            case Call::load_graph:
            {
                const std::string path(reinterpret_cast<const char *>(question.bytes.data()), question.bytes.size());
                answer.status = engine.load_graph(path.c_str());
                break;
            }
            case Call::create_brain: answer.status = engine.create_brain(question.read<fbt_brain_config>()); break;
            case Call::release_brain: answer.status = engine.release_brain(id); break;
            case Call::reset: answer.status = engine.reset(id); break;
            case Call::reset_all: answer.status = engine.reset(std::nullopt); break;
            case Call::rouse: answer.status = engine.rouse(id); break;
            case Call::mute: answer.status = engine.mute(id, question.values[1] != 0); break;
            case Call::restore: answer.status = restore(engine, id, question.bytes); break;
            case Call::device: attach(answer, engine.device()); break;
            case Call::memory:
            {
                fbt_memory reading{};
                answer.status = engine.memory(id, &reading);
                attach(answer, reading);
                break;
            }
            case Call::stats:
            {
                fbt_stats reading{};
                answer.status = engine.stats(reading);
                attach(answer, reading);
                break;
            }
            case Call::worker_detail:
                answer.bytes.resize(question.number(0));
                engine.worker_detail(reinterpret_cast<char *>(answer.bytes.data()), question.number(0));
                break;
            default: answer.status = FBT_UNSUPPORTED;
        }

        return answer;
    }
}
