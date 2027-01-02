// The conformance corpus (tests/conformance/corpus, or NINO_CORPUS) over the code nino-gen generates for its types
// (test/generated/Nino.Conformance.ts, and Nino.Conformance.TypedArrays.ts with --numeric-arrays typed; Nino.Codegen.Tests
// checks they are what nino-gen writes today): every valid case
// round trip compared against its bytes, every malicious case and every strict prefix of a valid case rejected with a
// NinoError. Types TypeScript has no form for (Half, BigInteger...) are left out by the generator with a
// warning; the cases of those types are skipped, and the list of them is checked so none is skipped by mistake.
import assert from "node:assert/strict";
import { existsSync, readFileSync } from "node:fs";
import { join } from "node:path";
import { describe, it } from "node:test";
import { deserialize, deserializeExact, NinoError, serialize, type NinoCodec } from "../src/nino.ts";
import * as generated from "./generated/Nino.Conformance.ts";
import * as typedArrays from "./generated/Nino.Conformance.TypedArrays.ts";

const corpus = process.env.NINO_CORPUS ?? join(import.meta.dirname, "..", "..", "..", "tests", "conformance", "corpus");
const present = existsSync(join(corpus, "index.json"));
if (!present && process.env.NINO_CORPUS_REQUIRED === "1")
  throw new Error(`NINO_CORPUS_REQUIRED=1 but no corpus at ${corpus}`);

/** The types the generator leaves out of TypeScript (its warnings), and the types holding them. */
const notGenerated = new Set([
  "Conformance.Floats", "Conformance.Scalars", "Conformance.Dates", "Conformance.BigValues",
  "Conformance.EmptyStruct", "Conformance.Empties",
  "Conformance.Targets.BigSlot", "Conformance.Targets.VersionSlot",
  "Conformance.Targets.HalfSet", "Conformance.Targets.MaybeHalfSet", "Conformance.Targets.HalfMap",
  "Conformance.BclRawOffset",
]);

/** The optional features of the corpus the generated code supports. */
const supported = new Set(["track-references"]);

type Codecs = Record<string, NinoCodec<unknown> | undefined>;

/** The generated codec of a .NET type: `<Name>Codec`, named after its last part. */
function codecOf(codecs: Codecs, type: string): NinoCodec<unknown> | undefined {
  return codecs[type.split(/[.+]/).at(-1)! + "Codec"];
}

function json(path: string): any {
  return JSON.parse(readFileSync(path, "utf8"));
}

/**
 * `deserializeExact` from a reader of its own: a codec that deserializes while `deserialize` runs gets a new
 * reader instead of the one `deserialize` reuses.
 */
function read(codec: NinoCodec<unknown>, data: Uint8Array): unknown {
  return deserialize({ read: () => deserializeExact(codec, data), write: codec.write }, new Uint8Array(0));
}

/** `deserializeExact`, which reads a value of up to 4 KiB from a copy in a reader it reuses. */
function deserialized(codec: NinoCodec<unknown>, data: Uint8Array): unknown {
  return deserializeExact(codec, data);
}

/**
 * `deserializeInto` that also rejects bytes after the value: `data` read into `target`, a value of the same type
 * (`NinoCodec.readInto`), which it returns.
 */
function readInto(codec: NinoCodec<unknown>, data: Uint8Array, target: unknown): unknown {
  return deserializeExact({ read: (r) => r.into(codec, target), write: codec.write }, data);
}

/** Reads hostile bytes into a valid value: it must fail as a fresh read does, and leave a value that can be written. */
function hostileInto(codec: NinoCodec<unknown>, data: Uint8Array, valid: Uint8Array, mayRead: boolean): void {
  const target = read(codec, valid);
  try {
    readInto(codec, data, target);
    assert.ok(mayRead, "read into a valid value");
  } catch (e) {
    assert.ok(e instanceof NinoError, String(e));
  }
  serialize(codec, target);
}

/** The cases of a group of the corpus, with their descriptions. */
function cases(group: "valid" | "malicious"): { name: string; c: any }[] {
  if (!present) return [];
  const index = json(join(corpus, "index.json"));
  assert.equal(index.corpusVersion, 2);
  return (index[group] as string[]).map((name) => ({ name, c: json(join(corpus, group, name + ".json")) }));
}

function skipReason(codecs: Codecs, c: any): string | null {
  if (c.optional && !supported.has(c.optional)) return `optional: ${c.optional}`;
  if (notGenerated.has(c.type)) {
    assert.equal(codecOf(codecs, c.type), undefined, `${c.type} is generated now: take it out of notGenerated`);
    return `${c.type} is not generated for TypeScript`;
  }
  return null;
}

// JavaScript Number may canonicalize NaN when a value goes through number[] storage. Check the one
// binary64 NaN in the Collections fixture as a Number and compare the rest of that fixture byte for byte.
// The typed-array fixture still uses byte equality throughout.
function assertRoundTrip(data: Uint8Array, expected: string, numberArrayNaN: boolean, message?: string): void {
  const actual = Buffer.from(data).toString("hex");
  if (!numberArrayNaN) {
    assert.equal(actual, expected, message);
    return;
  }
  const nan = "000000000000f8ff";
  const at = expected.indexOf(nan);
  assert.ok(at >= 0 && at % 2 === 0 && at === expected.lastIndexOf(nan));
  const view = new DataView(data.buffer, data.byteOffset, data.byteLength);
  assert.ok(Number.isNaN(view.getFloat64(at / 2, true)), message);
  assert.equal(actual.slice(0, at) + nan + actual.slice(at + nan.length), expected, message);
}

for (const [label, module] of [["generated code", generated], ["generated code with typed arrays", typedArrays]] as const) {
  const codecs = module as unknown as Codecs;
  describe(`conformance corpus over ${label}`, { skip: present ? false : "no corpus (set NINO_CORPUS)" }, () => {
    /** The bytes of the last valid case of each type: each case is also read into its value. */
    const previous = new Map<string, Uint8Array>();
    describe("valid", () => {
      for (const { name, c } of cases("valid")) {
        it(name, (t) => {
          const skip = skipReason(codecs, c);
          if (skip) return t.skip(skip);
          const codec = codecOf(codecs, c.type);
          assert.ok(codec, `no generated codec for ${c.type}`);
          const data = new Uint8Array(readFileSync(join(corpus, "valid", name + ".bin")));
          const expected = c.roundTrip ? Buffer.from(data).toString("hex") : c.reencoded;
          const numberArrayNaN = module === generated && name === "collections-values";
          assertRoundTrip(serialize(codec, read(codec, data)), expected, numberArrayNaN);
          assertRoundTrip(serialize(codec, deserialized(codec, data)), expected, numberArrayNaN);
          // Read into the value of the type's previous case (or its own): the same value.
          const into = readInto(codec, data, read(codec, previous.get(c.type) ?? data));
          assertRoundTrip(serialize(codec, into), expected, numberArrayNaN, "read into a value");
          previous.set(c.type, data);
        });
      }
    });

    describe("malicious", () => {
      for (const { name, c } of cases("malicious")) {
        it(name, (t) => {
          const skip = skipReason(codecs, c);
          if (skip) return t.skip(skip);
          const codec = codecOf(codecs, c.type);
          assert.ok(codec, `no generated codec for ${c.type}`);
          const data = new Uint8Array(readFileSync(join(corpus, "malicious", name + ".bin")));
          const valid = previous.get(c.type);
          if (valid) hostileInto(codec, data, valid, c.expected === "error-or-value");
          if (c.expected === "error-or-value") {
            for (const f of [read, deserialized]) {
              try {
                f(codec, data);
              } catch (e) {
                assert.ok(e instanceof NinoError, String(e));
              }
            }
            return;
          }
          assert.throws(() => read(codec, data), NinoError);
          assert.throws(() => deserialized(codec, data), NinoError);
        });
      }
    });

    describe("truncations", () => {
      const list = present ? json(join(corpus, "malicious", "truncations.json")) : { cases: [] };
      for (const c of list.cases as { case: string; type: string; optional?: string }[]) {
        it(c.case, (t) => {
          const skip = skipReason(codecs, c);
          if (skip) return t.skip(skip);
          const codec = codecOf(codecs, c.type)!;
          const data = new Uint8Array(readFileSync(join(corpus, "valid", c.case + ".bin")));
          for (let n = 0; n < data.length; n++) {
            assert.throws(() => read(codec, data.slice(0, n)), NinoError, `a prefix of ${n} bytes was read`);
            // The reader deserialize reuses still holds the whole value past the prefix: it must not read it.
            deserialized(codec, data);
            assert.throws(() => deserialized(codec, data.subarray(0, n)), NinoError, `a prefix of ${n} bytes was deserialized`);
            hostileInto(codec, data.subarray(0, n), data, false);
          }
        });
      }
    });
  });
}
