// Copyright Ian Pike. All Rights Reserved.

/*
 * Instruction encoding adapted from:
 * https://github.com/corsix/amx/blob/main/aarch64.h
 * https://github.com/corsix/amx/blob/main/Instructions.md
 *
 * MIT License
 *
 * Copyright (c) 2022 Peter Cawley
 *
 * Permission is hereby granted, free of charge, to any person obtaining a copy
 * of this software and associated documentation files (the "Software"), to deal
 * in the Software without restriction, including without limitation the rights
 * to use, copy, modify, merge, publish, distribute, sublicense, and/or sell
 * copies of the Software, and to permit persons to whom the Software is
 * furnished to do so, subject to the following conditions:
 *
 * The above copyright notice and this permission notice shall be included in all
 * copies or substantial portions of the Software.
 *
 * THE SOFTWARE IS PROVIDED "AS IS", WITHOUT WARRANTY OF ANY KIND, EXPRESS OR
 * IMPLIED, INCLUDING BUT NOT LIMITED TO THE WARRANTIES OF MERCHANTABILITY,
 * FITNESS FOR A PARTICULAR PURPOSE AND NONINFRINGEMENT. IN NO EVENT SHALL THE
 * AUTHORS OR COPYRIGHT HOLDERS BE LIABLE FOR ANY CLAIM, DAMAGES OR OTHER
 * LIABILITY, WHETHER IN AN ACTION OF CONTRACT, TORT OR OTHERWISE, ARISING FROM,
 * OUT OF OR IN CONNECTION WITH THE SOFTWARE OR THE USE OR OTHER DEALINGS IN THE
 * SOFTWARE.
 */

#pragma once

#if AZOTH_OS_APPLE && AZOTH_CPU_ARM && (defined(__clang__) || defined(__GNUC__))

#include "azoth/base/attr/force_inline.hpp"
#include "azoth/base/config/platform.hpp"
#include "azoth/base/pp/noexcept.hpp"
#include "azoth/core/debug/assert.hpp"

#include <bit>
#include <cstdint>


namespace azo::amx
{
	namespace detail_amx
	{
		template <unsigned Opcode>
		AZO_FORCE_INLINE void emit(std::uint64_t operand) AZO_NOEXCEPT
		{
			static_assert(Opcode <= 22 && Opcode != 17);

			// %x1 prints a name like x12. 0%x1 reads as hex 0x12 and the subtraction restores 12.
			asm volatile(".word (0x201000 + (%c0 << 5) + 0%x1 - ((0%x1 >> 4) * 6))" : : "i"(Opcode), "r"(operand) : "memory");
		}

		template <unsigned RegisterCount>
		[[nodiscard]] AZO_FORCE_INLINE std::uint64_t memory_operand(void const * const pointer, std::uint64_t const index) AZO_NOEXCEPT
		{
			AZO_ASSERT(index < RegisterCount, "AMX register index out of range");

			return std::bit_cast<std::uint64_t>(pointer) | (index << 56);
		}
	} // namespace detail_amx

	// Matrix mode operand of fma32. https://github.com/corsix/amx/blob/main/fma.md
	struct fma_operand
	{
		// Byte offsets into the 512-byte X and Y pools.
		std::uint64_t x_offset = 0;
		std::uint64_t y_offset = 0;

		// Z rows written are z_row + 4j for each enabled Y lane j.
		std::uint64_t z_row = 0;

		// Enables only the first lanes of Y. Zero enables every lane.
		std::uint64_t first_y_lanes = 0;

		// A skipped input drops out of x * y + z.
		bool skip_x = false;
		bool skip_z = false;

		[[nodiscard]] constexpr std::uint64_t encode() const AZO_NOEXCEPT
		{
			AZO_ASSERT(x_offset < 512U, "AMX X byte offset out of range");
			AZO_ASSERT(y_offset < 512U, "AMX Y byte offset out of range");
			AZO_ASSERT(z_row < 64U, "AMX Z row out of range");
			AZO_ASSERT(first_y_lanes < 32U, "AMX Y lane count out of range");

			return y_offset | (x_offset << 10) | (z_row << 20) | (std::uint64_t{ skip_z } << 27) | (std::uint64_t{ skip_x } << 29) |
				   (((std::uint64_t{ 2 } << 5) | first_y_lanes) << 32);
		}
	};

	// Enable AMX and zero its registers. Must not be nested.
	AZO_FORCE_INLINE void set() AZO_NOEXCEPT
	{
		asm volatile(
			"nop\n\t"
			"nop\n\t"
			"nop\n\t"
			".word 0x00201220"
			:
			:
			: "memory");
	}

	AZO_FORCE_INLINE void clr() AZO_NOEXCEPT
	{
		asm volatile(
			"nop\n\t"
			"nop\n\t"
			"nop\n\t"
			".word 0x00201221"
			:
			:
			: "memory");
	}

	class [[nodiscard]] scoped_state final
	{
	public:
		AZO_FORCE_INLINE scoped_state() AZO_NOEXCEPT
		{
			set();
		}

		AZO_FORCE_INLINE ~scoped_state() AZO_NOEXCEPT
		{
			clr();
		}

		scoped_state(scoped_state const &)			   = delete;
		scoped_state & operator=(scoped_state const &) = delete;
		scoped_state(scoped_state &&)				   = delete;
		scoped_state & operator=(scoped_state &&)	   = delete;
	};

	// https://github.com/corsix/amx/blob/main/ldst.md
	AZO_FORCE_INLINE void ldx(std::uint64_t operand) AZO_NOEXCEPT
	{
		detail_amx::emit<0>(operand);
	}

	AZO_FORCE_INLINE void ldy(std::uint64_t operand) AZO_NOEXCEPT
	{
		detail_amx::emit<1>(operand);
	}

	AZO_FORCE_INLINE void stx(std::uint64_t operand) AZO_NOEXCEPT
	{
		detail_amx::emit<2>(operand);
	}

	AZO_FORCE_INLINE void sty(std::uint64_t operand) AZO_NOEXCEPT
	{
		detail_amx::emit<3>(operand);
	}

	AZO_FORCE_INLINE void ldz(std::uint64_t operand) AZO_NOEXCEPT
	{
		detail_amx::emit<4>(operand);
	}

	AZO_FORCE_INLINE void stz(std::uint64_t operand) AZO_NOEXCEPT
	{
		detail_amx::emit<5>(operand);
	}

	AZO_FORCE_INLINE void ldzi(std::uint64_t operand) AZO_NOEXCEPT
	{
		detail_amx::emit<6>(operand);
	}

	AZO_FORCE_INLINE void stzi(std::uint64_t operand) AZO_NOEXCEPT
	{
		detail_amx::emit<7>(operand);
	}

	// Opcode 8 is EXTRX or EXTRH. Opcode 9 is EXTRY or EXTRV (the operand bits choose).
	AZO_FORCE_INLINE void extrx(std::uint64_t operand) AZO_NOEXCEPT
	{
		detail_amx::emit<8>(operand);
	}

	AZO_FORCE_INLINE void extry(std::uint64_t operand) AZO_NOEXCEPT
	{
		detail_amx::emit<9>(operand);
	}

	AZO_FORCE_INLINE void extrh(std::uint64_t operand) AZO_NOEXCEPT
	{
		detail_amx::emit<8>(operand);
	}

	AZO_FORCE_INLINE void extrv(std::uint64_t operand) AZO_NOEXCEPT
	{
		detail_amx::emit<9>(operand);
	}

	// https://github.com/corsix/amx/blob/main/fma.md
	AZO_FORCE_INLINE void fma64(std::uint64_t operand) AZO_NOEXCEPT
	{
		detail_amx::emit<10>(operand);
	}

	AZO_FORCE_INLINE void fms64(std::uint64_t operand) AZO_NOEXCEPT
	{
		detail_amx::emit<11>(operand);
	}

	AZO_FORCE_INLINE void fma32(std::uint64_t operand) AZO_NOEXCEPT
	{
		detail_amx::emit<12>(operand);
	}

	AZO_FORCE_INLINE void fms32(std::uint64_t operand) AZO_NOEXCEPT
	{
		detail_amx::emit<13>(operand);
	}

	AZO_FORCE_INLINE void fma16(std::uint64_t operand) AZO_NOEXCEPT
	{
		detail_amx::emit<15>(operand);
	}

	AZO_FORCE_INLINE void fms16(std::uint64_t operand) AZO_NOEXCEPT
	{
		detail_amx::emit<16>(operand);
	}

	// https://github.com/corsix/amx/blob/main/mac16.md
	AZO_FORCE_INLINE void mac16(std::uint64_t operand) AZO_NOEXCEPT
	{
		detail_amx::emit<14>(operand);
	}

	// https://github.com/corsix/amx/blob/main/vecint.md
	AZO_FORCE_INLINE void vecint(std::uint64_t operand) AZO_NOEXCEPT
	{
		detail_amx::emit<18>(operand);
	}

	AZO_FORCE_INLINE void vecfp(std::uint64_t operand) AZO_NOEXCEPT
	{
		detail_amx::emit<19>(operand);
	}

	AZO_FORCE_INLINE void matint(std::uint64_t operand) AZO_NOEXCEPT
	{
		detail_amx::emit<20>(operand);
	}

	AZO_FORCE_INLINE void matfp(std::uint64_t operand) AZO_NOEXCEPT
	{
		detail_amx::emit<21>(operand);
	}

	// https://github.com/corsix/amx/blob/main/genlut.md
	AZO_FORCE_INLINE void genlut(std::uint64_t operand) AZO_NOEXCEPT
	{
		detail_amx::emit<22>(operand);
	}

	// Typed forms. A load or store moves 64 bytes and names an X or Y register or a Z row.
	AZO_FORCE_INLINE void ldx(void const * const from, std::uint64_t const index) AZO_NOEXCEPT
	{
		ldx(detail_amx::memory_operand<8>(from, index));
	}

	AZO_FORCE_INLINE void ldy(void const * const from, std::uint64_t const index) AZO_NOEXCEPT
	{
		ldy(detail_amx::memory_operand<8>(from, index));
	}

	AZO_FORCE_INLINE void stx(void * const to, std::uint64_t const index) AZO_NOEXCEPT
	{
		stx(detail_amx::memory_operand<8>(to, index));
	}

	AZO_FORCE_INLINE void sty(void * const to, std::uint64_t const index) AZO_NOEXCEPT
	{
		sty(detail_amx::memory_operand<8>(to, index));
	}

	AZO_FORCE_INLINE void ldz(void const * const from, std::uint64_t const row) AZO_NOEXCEPT
	{
		ldz(detail_amx::memory_operand<64>(from, row));
	}

	AZO_FORCE_INLINE void stz(void * const to, std::uint64_t const row) AZO_NOEXCEPT
	{
		stz(detail_amx::memory_operand<64>(to, row));
	}

	AZO_FORCE_INLINE void fma32(fma_operand const operand) AZO_NOEXCEPT
	{
		fma32(operand.encode());
	}
} // namespace azo::amx

#endif
