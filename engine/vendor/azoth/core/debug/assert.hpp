#pragma once

#include <cassert>

#define AZO_ASSERT(condition, message) assert((condition) && (message))
