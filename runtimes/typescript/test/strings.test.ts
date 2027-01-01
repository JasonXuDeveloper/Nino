// Strings in both of Nino's encodings: the default (one byte per char when every char is at most U+00FF, else
// UTF-16, unpaired surrogates kept) and [NinoUtf8]. The runtime takes other paths in Node (Buffer's native methods)
// than in a browser; both are tested, the browser's on a copy of the module loaded without `Buffer`.
import assert from "node:assert/strict";
import { describe, it } from "node:test";
import * as node from "../src/nino.ts";
import { hex, toHex, strHeader } from "./codecs.ts";

type Runtime = typeof node;

/** The runtime as a browser has it: a second instance of the module, evaluated while `Buffer` is not defined. */
async function browser(): Promise<Runtime> {
  const global = globalThis as { Buffer?: unknown };
  const saved = global.Buffer;
  delete global.Buffer;
  try {
    return (await import(new URL("../src/nino.ts?browser", import.meta.url).href)) as Runtime;
  } finally {
    global.Buffer = saved;
  }
}

const latin1 = (n: number) => Array.from({ length: n }, (_, i) => String.fromCharCode(0x20 + ((i * 37) % 0xdf))).join("");
const ascii = (n: number) => Array.from({ length: n }, (_, i) => String.fromCharCode(0x61 + (i % 26))).join("");
const wide = (n: number) => Array.from({ length: n }, (_, i) => String.fromCharCode(0x4e00 + i)).join("");

/** Texts of every length the runtime treats differently (short, medium, the reader's window, chunks). */
const texts = [
  "", "a", "é", "\u0080\u0081\u009f", "ÿ", "﻿", "😀", "\ud800", "\udc00x", "a\ud800b", "x\udbff",
  ...[1, 7, 8, 9, 12, 13, 15, 16, 17, 23, 24, 25, 31, 32, 33, 42, 43, 63, 64, 65, 127, 128, 255, 256, 257, 4095, 4096,
    4097, 5000, 8191, 8192, 32767, 32768].flatMap((n) =>
    [ascii(n), latin1(n), wide(n), ascii(n) + "中", "中" + latin1(n), ascii(n) + "\ud800"]),
];

/** Lengths around every bound of the UTF-8 paths (one pass in JavaScript, Node's methods, the encoder, the kernels). */
const utf8Lengths = [
  ...Array.from({ length: 80 }, (_, i) => i + 1), 127, 128, 129, 255, 256, 257, 1023, 1024, 1025, 4097,
];

/** The bytes Nino writes for `text` in the default encoding. */
function expected(text: string): string {
  if ([...text].every((c) => c.length === 1 && c.charCodeAt(0) <= 0xff))
    return toHex(Uint8Array.from([...strHeader(2 * text.length + 1), ...Array.from(text, (c) => c.charCodeAt(0))]));
  const units = Array.from({ length: text.length }, (_, i) => text.charCodeAt(i));
  return toHex(Uint8Array.from([...strHeader(2 * text.length), ...units.flatMap((u) => [u & 0xff, u >> 8])]));
}

for (const [name, load] of [["Node", async () => node], ["browser", browser]] as const) {
  describe(`strings (${name})`, async () => {
    const { NinoReader, NinoWriter, NinoError } = await load();
    const write = (f: (w: InstanceType<typeof NinoWriter>) => void) => {
      const w = new NinoWriter();
      f(w);
      return w.toBytes();
    };
    /** Several values one after another, at an odd offset, as the reader's window sees them in a payload. */
    const read = <T>(bytes: Uint8Array, f: (r: InstanceType<typeof NinoReader>) => T): T => {
      const buffer = new Uint8Array(bytes.length + 5);
      buffer.set(bytes, 1);
      return f(new NinoReader(buffer.subarray(1, 1 + bytes.length)));
    };

    it("writes and reads every text in the default encoding", () => {
      for (const text of texts) {
        const bytes = write((w) => w.string(text));
        assert.equal(toHex(bytes), expected(text), JSON.stringify(text.slice(0, 20)));
        assert.equal(read(bytes, (r) => r.string()), text);
      }
    });

    it("reads many texts from one payload", () => {
      const bytes = write((w) => texts.forEach((t) => w.string(t)));
      assert.deepEqual(read(bytes, (r) => texts.map(() => r.string())), texts);
    });

    it("writes null as 0, and reads 0 as null", () => {
      assert.equal(toHex(write((w) => w.string(null))), "00");
      assert.equal(read(hex("00"), (r) => r.string()), null);
      assert.equal(read(hex("01"), (r) => r.string()), "");
      // Latin-1 text in the UTF-16 form (a StringBuilder's) reads too.
      assert.equal(read(hex("02 6100"), (r) => r.string()), "a");
    });

    it("writes and reads [NinoUtf8] text: char count plus one, byte count, bytes", () => {
      for (const text of texts.filter((t) => !/[\ud800-\udfff]/.test(t) || /😀/.test(t))) {
        const bytes = write((w) => w.utf8(text));
        const utf8 = new TextEncoder().encode(text);
        assert.equal(toHex(bytes), text.length === 0 ? "01"
          : toHex(Uint8Array.from([...strHeader(text.length + 1), ...strHeader(utf8.length), ...utf8])));
        assert.equal(read(bytes, (r) => r.utf8()), text);
      }
      assert.equal(toHex(write((w) => w.utf8(null))), "00");
      assert.equal(read(hex("00"), (r) => r.utf8()), null);
    });

    it("writes an unpaired surrogate as U+FFFD in UTF-8, as .NET does", () => {
      assert.equal(toHex(write((w) => w.utf8("a\ud800"))), "03" + "04" + "61efbfbd");
    });

    it("writes and reads [NinoUtf8] text of every length, with a char past ASCII first, in the middle and last", () => {
      const decoder = new TextDecoder("utf-8", { ignoreBOM: true });
      for (const n of utf8Lengths) {
        const half = n >> 1, chars = ["\u00e9", "\u4e2d", "\ud83d\ude00", "\ud800", "\udc00", "\ufffd", "\ufeff"];
        for (const text of [ascii(n), latin1(n), wide(n),
          ...chars.flatMap((c) => [c + ascii(n), ascii(half) + c + ascii(n - half), ascii(n) + c])]) {
          const utf8 = new TextEncoder().encode(text);
          const name = `${text.length} chars: ${JSON.stringify(text.slice(0, 20))}`;
          // Another value after it: the text ends where the next begins.
          const bytes = write((w) => { w.utf8(text); w.u8(0x7f); });
          assert.equal(toHex(bytes),
            toHex(Uint8Array.from([...strHeader(text.length + 1), ...strHeader(utf8.length), ...utf8, 0x7f])), name);
          assert.deepEqual(read(bytes, (r) => [r.utf8(), r.u8()]), [decoder.decode(utf8), 0x7f], name);
        }
      }
    });

    it("rejects invalid UTF-8 of every length, for the char counts a decoder without the check would find", () => {
      const lenient = new TextDecoder("utf-8", { ignoreBOM: true });
      /** The chars of a decoder that trusts each first byte. */
      const trusting = (utf8: Uint8Array) => {
        let chars = 0;
        for (let i = 0; i < utf8.length; i += utf8[i] < 0x80 ? 1 : utf8[i] < 0xe0 ? 2 : utf8[i] < 0xf0 ? 3 : 4)
          chars += utf8[i] < 0xf0 ? 1 : 2;
        return chars;
      };
      const rejects = (utf8: Uint8Array, chars: number) => {
        const bytes = Uint8Array.from([...strHeader(chars + 1), ...strHeader(utf8.length), ...utf8]);
        assert.throws(() => read(bytes, (r) => r.utf8()), NinoError, `${chars} chars: ${toHex(utf8.subarray(0, 60))}`);
      };
      // Alone or cut, a next byte that is none, overlong, a surrogate, past U+10FFFF.
      const invalid = [
        "80", "ff", "c3", "e4b8", "f09f98", "c328", "e42880", "e4b828", "f0289880", "f09f2880", "f09f9828", "c0af",
        "c1bf", "e080af", "e09fbf", "f08080af", "f08fbfbf", "eda080", "edbfbf", "f4908080",
      ].map((b) => hex(b));
      for (const n of utf8Lengths) {
        const text = new TextEncoder().encode(ascii(n));
        for (const bad of invalid)
          for (const at of [0, n >> 1, n]) {
            const utf8 = Uint8Array.from([...text.subarray(0, at), ...bad, ...text.subarray(at)]);
            rejects(utf8, lenient.decode(utf8).length);
            rejects(utf8, trusting(utf8));
          }
        // Valid text, one char fewer and one more: as many chars as bytes.
        const valid = Uint8Array.from([...text, 0xc3, 0xa9]);
        rejects(valid, n);
        rejects(valid, n + 2);
      }
    });

    it("rejects UTF-8 that is not, or does not fill the char count", () => {
      for (const bad of ["02 01 ff", "03 02 c328", "02 02 6161", "03 01 61", "04 02 c3a9", "02 04 f09f9880", "02",
        "02 81ffffff0f", "06 05 6161", "800000", "8001", "800200 01 61", "02 800100 61", "02 8101000000 61",
        "8101000080 01 61", "81ffffffff 01 61", "02 8100000080 61", "02 ffffffff1f 61", "02 82 61", "ff 01 61"])
        assert.throws(() => read(hex(bad), (r) => r.utf8()), NinoError, bad);
    });

    it("rejects lengths the data does not hold", () => {
      for (const bad of ["07 6161", "04 610062", "81ffffffff", "81feffffff", "800000", "8081", "800300 616263", "80",
        "", "807f00", "8100000000", "81ffff0000", "8207000000 616263", "ffffffff0f", "ff", "02", "808100 61",
        "81000001"])
        assert.throws(() => read(hex(bad), (r) => r.string()), NinoError, bad);
    });
  });
}
