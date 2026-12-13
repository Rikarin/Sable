#!/usr/bin/env python3
"""CrcFolding.sb's CRC folding and reduction constants, worked out and checked.

    python3 -I tools/conformance/hashing/constants.py

Prints, for each CRC, the four folding constants of Sable.IO.Hashing's
CrcFolding.sb (crcBy64, crcBy16) and the three of its Barrett reduction
(crcBarrett), and checks what it does with them (four lanes of sixteen
bytes, sixty-four bytes a step, then sixteen, or one lane sixteen bytes a
step for fewer than sixty-four; the sixteen bytes left reduced to the
register, then the bytes after them) against the CRC computed a bit at a
time, at every length from 16 to 300 and some thousands. Exits with 1 if any
differs.

A reflected CRC's lane is its sixteen bytes as a little-endian number, whose
bit i is the coefficient of x^(127 - i); its low half is the first eight bytes.
Moving a lane D bits on is multiplying it by x^D modulo the polynomial: the
high half (in the polynomial's terms) by x^(D + 64), the low by x^D. A carry-less
product of two bit-reversed 64-bit numbers is the bit-reversed 127-bit product,
one bit short of a lane, so each constant is one power of x less, reversed into
64 bits. ECMA-182's CRC is not reflected: its lane is the bytes as a big-endian
number, whose high half comes first, and its constants are x^(D + 64) and x^D,
aligned to the top of 64 bits as its register is.

The reduction: the sixteen bytes W0 W1 (as polynomials, the first the higher)
given to a CRC of width n from a state of zero leave (W0 x^(64+n) + W1 x^n)
mod P, which is T = W0 (x^(64+n) mod P) + W1 (P - x^n), of degree under
64 + n, reduced by Barrett's quotient: with mu = x^(64+n) / P (of degree 64),
T / P is (T / x^n) mu / x^64, and the register is T + (T / P) P, its low n
bits. For a reflected CRC every value is its reversal, a product one bit short
of 128 as above, and the shifts follow: see reduced().
"""

import random
import sys

M64 = (1 << 64) - 1

# name: polynomial, width, reflected, initial value, final xor, check value
CRCS = {
    "CRC_32": (0x04C11DB7, 32, True, 0xFFFFFFFF, 0xFFFFFFFF, 0xCBF43926),
    "CRC_32C": (0x1EDC6F41, 32, True, 0xFFFFFFFF, 0xFFFFFFFF, 0xE3069283),
    "CRC_64_NVME": (0xAD93D23594C93659, 64, True, M64, M64, 0xAE8B14860A799888),
    "CRC_64_ECMA": (0x42F0E1EBA9EA3693, 64, False, 0, 0, 0x6C40DF5F0B497347),
    "CRC_64_XZ": (0x42F0E1EBA9EA3693, 64, True, M64, M64, 0x995DC9BBDF1939FA),
}


def clmul(a, b):
    product = 0
    while b:
        if b & 1:
            product ^= a
        a <<= 1
        b >>= 1
    return product


def x_to_the(n, polynomial, width):
    """x^n modulo x^width + the polynomial, as a number of width bits."""
    value = 1 << n
    full = 1 << width | polynomial
    while value.bit_length() > width:
        value ^= full << (value.bit_length() - 1 - width)
    return value


def reverse(value, bits):
    return int(format(value, f"0{bits}b")[::-1], 2)


def constants(polynomial, width, reflected):
    """What a lane's low half and high half are multiplied by, to move it 64
    bytes on, then 16."""
    if reflected:
        k = lambda n: reverse(x_to_the(n, polynomial, width), 64)
        return [k(575), k(511), k(191), k(127)]
    k = lambda n: x_to_the(n, polynomial, width) << (64 - width)
    return [k(512), k(576), k(128), k(192)]


def barrett(polynomial, width, reflected):
    """The reduction's four constants, as crc_reduce uses them: what the
    lane's low half and its high are multiplied by, then the quotient and
    the polynomial. Before they are shifted for the register: x^(64+n) mod P,
    P less x^n, and x^(64+n) / P less x^64, reversed into 64 bits for a
    reflected CRC. A reflected CRC-32's products are shifted 31 bits down, so
    that its register is in a half of its own (the constants' low 32 bits are
    zero, so nothing is lost)."""
    quotient, value = 0, 1 << (64 + width)
    while value.bit_length() > width:
        shift = value.bit_length() - 1 - width
        quotient |= 1 << shift
        value ^= (1 << width | polynomial) << shift
    assert quotient >> 64 == 1
    fold, quotient = x_to_the(64 + width, polynomial, width), quotient & M64
    if not reflected:
        return [polynomial, fold, quotient, polynomial]
    fold, poly, quotient = reverse(fold, 64), reverse(polynomial, 64), reverse(quotient, 64)
    if width == 32:
        assert fold & 0x7FFFFFFF == 0 and poly & 0x7FFFFFFF == 0
        return [fold >> 31, poly >> 31, quotient, poly >> 31]
    return [fold, poly, quotient, poly]


def reduced(lane, polynomial, width, reflected):
    """The register the sixteen bytes of a lane leave, as CrcFolding.sb's
    crcReduce works it out."""
    k = barrett(polynomial, width, reflected)
    low, high = lane & M64, lane >> 64
    t = clmul(low, k[0]) ^ clmul(high, k[1])
    if not reflected:
        q = t ^ clmul(t >> 64, k[2])
        return (t ^ clmul(q >> 64, k[3])) & M64
    # t is T reversed into 128 bits and shifted one down (a CRC-32's 32), and
    # so is the quotient's product: the low half of (s << 1) mu is that of
    # s mu, shifted one up.
    s = (t << 1 if width == 64 else t) & M64
    q = (s ^ clmul(s << 1 & M64, k[2])) & M64
    w = t ^ clmul(q, k[3])
    return (w >> 63 if width == 64 else w >> 64) & ((1 << width) - 1)


def crc_bits(data, polynomial, width, reflected, initial, final):
    """The CRC a bit at a time."""
    crc = initial
    mask = (1 << width) - 1
    for byte in data:
        if reflected:
            crc ^= byte
            for _ in range(8):
                crc = crc >> 1 ^ reverse(polynomial, width) if crc & 1 else crc >> 1
        else:
            crc ^= byte << (width - 8)
            for _ in range(8):
                crc = (crc << 1 ^ polynomial) & mask if crc >> (width - 1) & 1 else crc << 1 & mask
    return crc ^ final


def folded(data, polynomial, width, reflected, state):
    """What CrcFolding.sb does: the sixteen bytes that stand for the whole
    sixty-four and more, a multiple of sixteen, and how many bytes they are."""
    order = "little" if reflected else "big"
    k = constants(polynomial, width, reflected)

    def lane(at):
        return int.from_bytes(data[at:at + 16], order)

    def fold(value, low, high, following):
        return clmul(value & M64, low) ^ clmul(value >> 64, high) ^ following

    first = lane(0) ^ (state if reflected else state << (128 - width))
    if len(data) < 64:
        value, at = first, 16
    else:
        lanes = [first] + [lane(16 * i) for i in range(1, 4)]
        at = 64
        while len(data) - at >= 64:
            lanes = [fold(lanes[i], k[0], k[1], lane(at + 16 * i)) for i in range(4)]
            at += 64
        value = lanes[0]
        for i in range(1, 4):
            value = fold(value, k[2], k[3], lanes[i])
    while len(data) - at >= 16:
        value = fold(value, k[2], k[3], lane(at))
        at += 16
    return value.to_bytes(16, order), at


def main():
    random_bytes = random.Random(69)
    failed = 0
    for name, (polynomial, width, reflected, initial, final, check) in CRCS.items():
        print(f"{name}: " + ", ".join(f"0x{c:016x}" for c in constants(polynomial, width, reflected)))
        print("  Barrett: " + ", ".join(f"0x{c:016x}" for c in barrett(polynomial, width, reflected)))
        if crc_bits(b"123456789", polynomial, width, reflected, initial, final) != check:
            print(f"  FAIL: the check value")
            failed += 1
        order = "little" if reflected else "big"
        for count in [*range(16, 301), 1000, 4144, 4160]:
            data = bytes(random_bytes.randrange(256) for _ in range(count))
            rest, at = folded(data, polynomial, width, reflected, initial)
            # The register given back is the CRC before its final xor.
            want = crc_bits(data, polynomial, width, reflected, initial, final)
            if crc_bits(rest + data[at:], polynomial, width, reflected, 0, final) != want:
                print(f"  FAIL: folded over {count} bytes")
                failed += 1
            register = reduced(int.from_bytes(rest, order), polynomial, width, reflected)
            if crc_bits(data[at:], polynomial, width, reflected, register, final) != want:
                print(f"  FAIL: folded and reduced over {count} bytes")
                failed += 1
    sys.exit(1 if failed else 0)


if __name__ == "__main__":
    main()
