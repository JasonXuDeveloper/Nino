import { decodeLatin1 } from "./text.ts";

/** Milliseconds between 0001-01-01 and 1970-01-01. */
export const unixEpochMilliseconds = 62135596800000;
/** Milliseconds between 0001-01-01 and 10000-01-01: past `DateTime.MaxValue`. */
export const maxDateMilliseconds = 315537897600000;
/** The char codes of each byte's high and low hex digit. */
export const hexHigh = Uint8Array.from({ length: 256 }, (_, i) => "0123456789abcdef".charCodeAt(i >> 4));
export const hexLow = Uint8Array.from({ length: 256 }, (_, i) => "0123456789abcdef".charCodeAt(i & 15));
/** The value of each hex digit by its char code, else -1. */
export const hexValues = Int8Array.from({ length: 128 }, (_, c) =>
  c >= 48 && c <= 57 ? c - 48 : (c | 32) >= 97 && (c | 32) <= 102 ? (c | 32) - 87 : -1);

/** The chars of the text `decimalText` builds: at most 29 digits, a point and a sign. */
const decimalChars = new Uint8Array(32);
/**
 * The text of a `System.Decimal` of `units` (below 2^32) and `scale` (at most 28), its digits from the last to the
 * first: with the number's own text padded, cut and joined, an array of `decimal?` took a fifth longer to read.
 */
export function decimalText(units: number, scale: number, negative: boolean): string {
  let at = decimalChars.length;
  // Down to one digit before the point, which a value below 1 has too.
  for (let left = scale; units !== 0 || left >= 0; left--) {
    if (left === 0 && scale !== 0) decimalChars[--at] = 46;
    const tenth = (units / 10) >>> 0;
    decimalChars[--at] = 48 + units - 10 * tenth;
    units = tenth;
  }
  if (negative) decimalChars[--at] = 45;
  return decodeLatin1(decimalChars, at, decimalChars.length - at);
}
