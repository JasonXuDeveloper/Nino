// Deep nesting: past 128 open class bodies a body is deferred (after the top-level object, or in a section at the end
// of the outermost region), so any depth costs a bounded stack; bodies that cannot be deferred, and structs that hold
// themselves, fail past 512; cycles fail. The byte layout is checked against .NET by runtimes/csharp/tests/Nino.Codegen.Integration.Tests.
import assert from "node:assert/strict";
import { describe, it } from "node:test";
import { deserialize, deserializeExact, deserializeInto, NinoError, serialize, type NinoCodec } from "../src/nino.ts";
import {
  chain, Chain, ChainCodec, Coupling, CouplingCodec, Hook, HookCodec, int32, Nest, NestCodec, Record, RecordCodec, tolerant, TolerantCodec, values,
} from "./codecs.ts";
import { OrchardHolderCodec } from "./generated/Nino.Codegen.Tests.ts";
import { TreeHolderCodec } from "./generated/Nino.Conformance.ts";

const range = (n: number) => Array.from({ length: n }, (_, i) => i + 1);

describe("deep nesting", () => {
  it("writes and reads chains of any length with a bounded stack", () => {
    for (const length of [1, 127, 128, 129, 130, 256, 1000, 100000]) {
      const bytes = serialize(ChainCodec, chain(length));
      assert.deepEqual(values(deserialize(ChainCodec, bytes)), range(length), `length ${length}`);
    }
  });

  it("writes no more bytes when it defers: one presence byte and one int per link", () => {
    for (const length of [100, 129, 1000]) assert.equal(serialize(ChainCodec, chain(length)).length, 1 + 5 * length);
  });

  it("writes and reads deep version tolerant chains, deferred into the outermost region's section", () => {
    for (const length of [127, 128, 129, 300, 20000]) {
      const bytes = serialize(TolerantCodec, tolerant(length));
      assert.deepEqual(values(deserialize(TolerantCodec, bytes)), range(length), `length ${length}`);
      // The outermost region's length has the section flag once anything was deferred.
      const flagged = (new DataView(bytes.buffer, bytes.byteOffset).getInt32(1, true) & 0x80000000) !== 0;
      assert.equal(flagged, length > 128, `length ${length}`);
    }
  });

  it("reads data nested in place deeper than any writer nests it, with a bounded stack", () => {
    const bytes = [1];
    for (let i = 1; i <= 200000; i++) bytes.push(...int32(i), i < 200000 ? 1 : 0);
    assert.deepEqual(values(deserialize(ChainCodec, Uint8Array.from(bytes))), range(200000));
  });

  it("rejects a region nested in place past 128 (a writer would have written a section)", () => {
    let body: number[] = [0];
    for (let i = 300; i > 0; i--) {
      const members = [...int32(i), ...body];
      body = [1, ...int32(members.length), ...members];
    }
    assert.throws(() => deserialize(TolerantCodec, Uint8Array.from(body)), /missing deferred bodies/);
  });

  it("writes and reads classes that cannot be deferred in place, up to 512 bodies", () => {
    const record = (n: number) => {
      let head: Record | null = null;
      for (let i = n; i > 0; i--) head = Object.assign(new Record(), { value: i, next: head });
      return head;
    };
    assert.deepEqual(values(deserialize(RecordCodec, serialize(RecordCodec, record(512)))), range(512));
    assert.throws(() => serialize(RecordCodec, record(513)), NinoError);
    const forged = [1];
    for (let i = 1; i <= 100000; i++) forged.push(...int32(i), i < 100000 ? 1 : 0);
    assert.throws(() => deserialize(RecordCodec, Uint8Array.from(forged)), NinoError);
  });

  it("counts structs that hold themselves, up to 512", () => {
    const nest = (n: number) => {
      let v = Object.assign(new Nest(), { value: n });
      for (let i = n - 1; i > 0; i--) v = Object.assign(new Nest(), { value: i, inner: [v] });
      return v;
    };
    assert.equal(deserialize(NestCodec, serialize(NestCodec, nest(512))).value, 1);
    assert.throws(() => serialize(NestCodec, nest(513)), NinoError);
    const forged: number[] = [];
    for (let i = 1; i < 100000; i++) forged.push(...int32(i), ...int32(1));
    forged.push(...int32(100000), ...int32(-1));
    assert.throws(() => deserialize(NestCodec, Uint8Array.from(forged)), NinoError);
  });

  it("counts a struct beside the class it holds itself through: two of the 512 a level", () => {
    const hook = (n: number) => {
      let v = Object.assign(new Hook(), { value: n });
      for (let i = n - 1; i > 0; i--) v = Object.assign(new Hook(), { value: i, next: Object.assign(new Coupling(), { hook: v }) });
      return v;
    };
    // 256 structs with 255 classes between them; one more of each is 513.
    const bytes = serialize(HookCodec, hook(256));
    assert.equal(deserialize(HookCodec, bytes).value, 1);
    assert.throws(() => serialize(HookCodec, hook(257)), NinoError);
    assert.throws(() => deserialize(HookCodec, Uint8Array.from([...int32(0), 1, ...bytes])), NinoError);
    // The class first: its body is refused with 512 open, though only half of them are classes.
    const coupling = (n: number) => Object.assign(new Coupling(), { hook: hook(n) });
    assert.equal(deserialize(CouplingCodec, serialize(CouplingCodec, coupling(256)))!.hook.value, 1);
    assert.throws(() => serialize(CouplingCodec, coupling(257)), NinoError);
  });

  it("rejects cycles, short or long, instead of writing forever", () => {
    for (const length of [1, 2, 127, 128, 129, 1000]) {
      const head = chain(length);
      let last = head;
      while (last.next !== null) last = last.next;
      last.next = head;
      assert.throws(() => serialize(ChainCodec, head), NinoError, `length ${length}`);
    }
    const struct = new Nest();
    struct.inner = [struct];
    assert.throws(() => serialize(NestCodec, struct), NinoError);
  });

  it("writes again after a cycle failed", () => {
    const head = chain(300);
    head.next!.next = head;
    assert.throws(() => serialize(ChainCodec, head), NinoError);
    assert.deepEqual(values(deserialize(ChainCodec, serialize(ChainCodec, chain(300)))), range(300));
  });

  it("rejects truncated deep data at every length", () => {
    for (const bytes of [serialize(ChainCodec, chain(300)), serialize(TolerantCodec, tolerant(300))]) {
      const codec = bytes.length === 1 + 5 * 300 ? ChainCodec : TolerantCodec;
      for (let cut = 0; cut < bytes.length; cut++)
        assert.throws(() => deserialize(codec as typeof ChainCodec, bytes.subarray(0, cut)), NinoError, `cut ${cut}`);
    }
  });

  it("rejects forged sections", () => {
    const bytes = serialize(TolerantCodec, tolerant(200)), view = new DataView(bytes.buffer, bytes.byteOffset);
    const length = view.getInt32(1, true) & 0x7fffffff, offsetAt = 5 + length - 4;
    const forge = (at: number, value: number) => {
      const copy = bytes.slice();
      new DataView(copy.buffer).setInt32(at, value, true);
      return copy;
    };
    const members = view.getInt32(offsetAt, true);
    for (const forged of [
      forge(offsetAt, -1), forge(offsetAt, length), forge(offsetAt, 0x7fffffff), // the section's offset
      forge(1, 0x80000003), forge(1, 0x80000000 | (length + 1)), forge(1, -1), // the region's length
      forge(5 + members + 4, 0x7fffffff), forge(5 + members + 4, -1), // an entry's length
      forge(5 + members, 12345), // an entry's key: no entry for the body
    ])
      assert.throws(() => deserialize(TolerantCodec, forged), NinoError);
  });

  it("checks a section before reading any member, as .NET, Go and Rust do", () => {
    const bytes = serialize(TolerantCodec, tolerant(300)), view = new DataView(bytes.buffer, bytes.byteOffset);
    const length = view.getInt32(1, true) & 0x7fffffff, offsetAt = 5 + length - 4;
    const members = view.getInt32(offsetAt, true), first = 5 + members;
    const second = first + 8 + view.getInt32(first + 4, true);
    assert.ok(second < offsetAt, "two entries at least");
    const forge = (at: number, value: number) => {
      const copy = bytes.slice();
      new DataView(copy.buffer).setInt32(at, value, true);
      return copy;
    };
    const cases: [string, Uint8Array, RegExp][] = [
      ["no entry (the offset at the section's end)", forge(offsetAt, length - 4), /invalid offset of deferred bodies/],
      ["the members read as the section", forge(offsetAt, 0), /invalid section of deferred bodies/],
      ["an entry keyed past itself", forge(first, members + 1), /invalid section of deferred bodies/],
      ["keys not increasing", forge(second, view.getInt32(first, true)), /invalid section of deferred bodies/],
      ["a negative key", forge(first, -1), /invalid section of deferred bodies/],
      ["an entry cut by the offset", forge(first + 4, offsetAt - first - 8 + 1), /invalid section of deferred bodies/],
    ];
    for (const [name, forged, error] of cases) assert.throws(() => deserialize(TolerantCodec, forged), error, name);
    // A flag on a region inside another: only the outermost region holds a section.
    const inner = serialize(TolerantCodec, tolerant(2)), at = 1 + 4 + 4 + 1;
    const flagged = inner.slice();
    new DataView(flagged.buffer).setInt32(at, new DataView(inner.buffer, inner.byteOffset).getInt32(at, true) | 0x80000000,
      true);
    assert.throws(() => deserialize(TolerantCodec, flagged), /region inside another region/);
  });

  it("leaves no state behind in the shared writer when a deep value fails", () => {
    const head = chain(5000);
    let last: Chain = head;
    while (last.next !== null) last = last.next;
    last.next = head.next!.next;
    assert.throws(() => serialize(ChainCodec, head), NinoError);
    assert.equal(serialize(ChainCodec, chain(1)).length, 6);
  });
});

// Where the nesting of a collection that holds itself ends, as in .NET: the class's body is one of the 512 levels, the
// outermost collection none, and an element inside it one more than what holds it, an empty or null one too.
describe("collections of themselves", () => {
  /** How a class is written whose one member with a value is such a collection. */
  interface Layout {
    /** The class's bytes around the collection. */
    before: number[];
    after: number[];
    /** The bytes around its element `i`. */
    open(i: number): number[];
    close: number[];
  }

  const none = int32(-1), nothing = () => [];
  const key = (i: number) => [...serialize({ read: (r) => r.string(), write: (w, v) => w.string(v) }, `${i}`)];

  /** The class whose collection has an element for each of `items`: so many collections in each other around `leaf`. */
  function nested({ before, after, open, close }: Layout, leaf: number[], items: number[]): Uint8Array {
    const elements = items.flatMap((levels, i) => [
      ...open(i), ...Array.from({ length: levels }, () => [...int32(1), ...open(0)]).flat(), ...leaf,
      ...Array.from({ length: levels + 1 }, () => close).flat(),
    ]);
    return Uint8Array.from([...before, ...int32(items.length), ...elements, ...after]);
  }

  /**
   * Reads, reads into and writes the last level that fits and refuses the next, alone and behind an element that is one
   * level short of it (a count that is off after an element moves the limit of the one behind it). `wrap` puts the
   * collection of a value into a new one, as its only element.
   */
  function check<T>(codec: NinoCodec<T | null>, layout: Layout, wrap: (value: T) => void): void {
    const tooDeep = /nested deeper than 512 bodies/;
    for (const leaf of [int32(0), none])
      for (const [fits, deeper] of [[[510], [511]], [[509, 510], [510, 511]]]) {
        const data = nested(layout, leaf, fits), refused = nested(layout, leaf, deeper);
        const value = deserializeExact(codec, data)!;
        assert.deepEqual(serialize(codec, value), data);
        assert.deepEqual(serialize(codec, deserializeInto(codec, data, value)), data);
        wrap(value);
        assert.throws(() => serialize(codec, value), tooDeep, `writing ${deeper}`);
        assert.throws(() => deserialize(codec, refused), tooDeep, `reading ${deeper}`);
        assert.throws(() => deserializeInto(codec, refused, value), tooDeep, `reading ${deeper} into a value`);
      }
  }

  it("counts a list's items", () => {
    check(TreeHolderCodec, { before: [1], after: none, open: nothing, close: [] }, (v) => { v.Tree = [v.Tree]; });
  });

  it("counts a map's values", () => {
    check(TreeHolderCodec, { before: [1, ...none], after: [], open: key, close: [] },
      (v) => { v.DictTree = new Map([["0", v.DictTree]]); });
  });

  it("counts the lists in a list's tuples", () => {
    check(OrchardHolderCodec, { before: [1], after: [], open: nothing, close: int32(7) },
      (v) => { v.orchard = [[v.orchard, 7]]; });
  });
});
