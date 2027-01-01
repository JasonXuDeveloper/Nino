//go:build !purego

package nino

import (
	"math/bits"
	"unsafe"
)

// The string paths' NEON kernels (strings_wire_arm64.s, written by internal/asm), taken on every arm64
// processor (NEON is part of the architecture); with the purego build tag the Go loops write and read the same
// bytes.

const tierNEON = 1

// wireMinText is the fewest bytes of a text, from its first char above ASCII on, for which the writer calls its kernel:
// the Go loops write a shorter one sooner. At 24 bytes the kernel's step for a run of 2- or 3-byte chars begins to gain
// on Neoverse (0.7 to 1.0 of the loops' time); its step for mixed text still takes 1.3 to 2.3 times theirs there.
const wireMinText = 24

// wireMinMixedPart is wireMinPart for text that is not a run of 3-byte chars. The kernel's step for mixed text gains
// little over the Go loops on Neoverse, so a short part does not pay for what it costs: text of 60 bytes in chars of 2
// took 1.7 (N2) and 2.1 times (V3) as long with one. From 256 bytes on every script gains (llvm-mca, twenty texts) but
// emoji alone.
const wireMinMixedPart = 256

// wirePart tells whether the writer's kernel is to take a part of the text at src, bytes i to m (wireMinPart or more),
// in place of the Go loops.
func wirePart(src unsafe.Pointer, i, m int) bool {
	a, b := load64(src, i), load64(src, i+8)
	if m-i >= wireMinMixedPart {
		// Not of a run of 4-byte chars (leads at bytes 0, 4, 8 and 12): a V3 takes 10.3 ns for 16 bytes of them in the
		// kernel and 9.0 in the loops.
		const leads = 0x000000F0000000F0
		return a&b&leads != leads
	}
	// Of a run of 3-byte chars as long as the least part: leads at bytes 0, 3, 6, 9, 12 and 15, which is how the kernel
	// tells one, and at 57, 60 and 63, unless a shorter char in between has moved them.
	const leads = 0x00E00000E00000E0
	return a&bits.RotateLeft64(b&load64(src, i+56), -8)&leads == leads
}

// writeTiers and readTiers are the tiers of the string writer's and reader's vector paths, the best last;
// writeTier and readTier are the ones taken (0: the Go loops), set otherwise only by tests that compare them.
var writeTiers, readTiers = []int{tierNEON}, []int{tierNEON}

var writeTier, readTier = best(writeTiers), best(readTiers)

// tierName names a tier in tests.
func tierName(t int) string { return [...]string{"Go", "NEON"}[t] }

// hasWire and hasRead tell whether the writer and the reader have a vector path here; useWire and useRead whether
// one is taken.
var hasWire, hasRead = len(writeTiers) > 0, len(readTiers) > 0

var useWire, useRead = hasWire, hasRead

// latin1UTF8NEON writes n Latin-1 bytes at src as UTF-8 at dst (room for 2*n+16 bytes) and returns the bytes
// written; utf16UTF8NEON writes units UTF-16 code units at src as WTF-8 at dst (room for 3*units+16). Both read
// only the text.
//
//go:noescape
func latin1UTF8NEON(dst, src unsafe.Pointer, n int) int

//go:noescape
func utf16UTF8NEON(dst, src unsafe.Pointer, units int) int

func readUTF16(dst, src unsafe.Pointer, units int) int { return utf16UTF8NEON(dst, src, units) }

func readLatin1(dst, src unsafe.Pointer, n int) int { return latin1UTF8NEON(dst, src, n) }

// utf8ScanNEON is utf8Scan of the n bytes at src (n > 0), 16 at a time: their UTF-16 code units, or -1 when they
// are not strict UTF-8.
//
//go:noescape
func utf8ScanNEON(src unsafe.Pointer, n int) int

func scanUTF8(src unsafe.Pointer, n int) int { return utf8ScanNEON(src, n) }

// wireStringNEON converts src[i:n] (n > i, the bytes before i ASCII) to Latin-1 at dst+i, returning the bytes
// written, or to UTF-16 at dst+2*i, returning ^units; for text that is not WTF-8 it returns wireInvalid. dst has
// room for 2*n+wireSlack bytes.
//
//go:noescape
func wireStringNEON(dst unsafe.Pointer, i int, src unsafe.Pointer, n int) int

// wireStringsNEON writes strings from strs (count of them: strings, or pointers to them when ptrs, nil the null
// string) at dst (room bytes), each with its one-byte header, while each has room for 1+2*len+wireSlack bytes and is WTF-8
// of fewer than wireMaxText (64) bytes; it returns how many it wrote and the bytes they took.
//
//go:noescape
func wireStringsNEON(dst unsafe.Pointer, room int, strs unsafe.Pointer, count int, ptrs bool) (done, written int)

func wireString(dst unsafe.Pointer, i int, src unsafe.Pointer, n int) int {
	return wireStringNEON(dst, i, src, n)
}

func wireStrings(dst unsafe.Pointer, room int, strs unsafe.Pointer, count int, ptrs bool) (done, written int) {
	return wireStringsNEON(dst, room, strs, count, ptrs)
}
