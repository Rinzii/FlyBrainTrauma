#pragma once

#include "helper_wire.hpp"
#include "runtime.hpp"

namespace fbt::helper
{
    Message serve(Engine &engine, const Message &question);
}
