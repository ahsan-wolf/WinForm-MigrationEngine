// cs-runtime.ts — runtime for code transpiled from C# by Migrator.Transpiler. Framework-free TypeScript, no dependencies.
// Collections keep the C# member names (Add, Count, ContainsKey, ...) so translated calls stay one to one.
// Known differences from .NET: no 32-bit integer overflow, no culture-aware compare/format, `long`/`decimal` are doubles,
// LINQ is eager (not deferred), dictionary/set keys compare by value only for primitives and dates.
/* eslint-disable @typescript-eslint/no-explicit-any */

// ---------- references (ref / out arguments) ----------
export interface Ref<T> { value: T }
export function csRef<T>(get: () => T, set: (v: T) => void): Ref<T> {
  return { get value(): T { return get(); }, set value(v: T) { set(v); } };
}
export function csRefDiscard<T>(): Ref<T> { return { value: undefined as unknown as T }; }

// ---------- exceptions ----------
export class Exception extends Error {
  Message: string;
  InnerException: Exception | null;
  constructor(message?: string, inner?: Exception | null) {
    super(message ?? "");
    Object.setPrototypeOf(this, new.target.prototype);
    this.name = new.target.name;
    this.Message = message ?? "";
    this.InnerException = inner ?? null;
  }
  get StackTrace(): string { return this.stack ?? ""; }
  ToString(): string { return `${this.name}: ${this.Message}`; }
}
export class SystemException extends Exception {}
export class ArgumentException extends SystemException { ParamName: string | null = null; constructor(message?: string, paramName?: string) { super(message); this.ParamName = paramName ?? null; } }
export class ArgumentNullException extends ArgumentException {}
export class ArgumentOutOfRangeException extends ArgumentException {}
export class InvalidOperationException extends SystemException {}
export class NotImplementedException extends SystemException {}
export class NotSupportedException extends SystemException {}
export class FormatException extends SystemException {}
export class DivideByZeroException extends SystemException {}
export class OverflowException extends SystemException {}
export class KeyNotFoundException extends SystemException {}
export class NullReferenceException extends SystemException {}
export class IndexOutOfRangeException extends SystemException {}
export class InvalidCastException extends SystemException {}
export class TimeoutException extends SystemException {}
export class ObjectDisposedException extends InvalidOperationException {}
export class IOException extends SystemException {}
export class FileNotFoundException extends IOException {}

/** The Exception a catch clause sees for anything thrown (JS runtime errors become the closest .NET exception). */
export function csCatch(e: unknown): Exception {
  if (e instanceof Exception) return e;
  if (e instanceof TypeError) return new NullReferenceException(e.message);
  if (e instanceof RangeError) return new ArgumentOutOfRangeException(e.message);
  if (e instanceof Error) return new Exception(e.message);
  return new Exception(String(e));
}
export function csThrow(e: unknown): never { throw e; }

// ---------- small shared types ----------
export interface CsDisposable { Dispose(): void }
export interface CsComparable<T> { CompareTo(other: T): number }
export interface CsEquatable<T> { Equals(other: T): boolean }
export class CsEventArgs { static readonly Empty: CsEventArgs = new CsEventArgs(); }
export enum StringSplitOptions { None = 0, RemoveEmptyEntries = 1, TrimEntries = 2 }
export enum StringComparison { CurrentCulture = 0, CurrentCultureIgnoreCase = 1, InvariantCulture = 2, InvariantCultureIgnoreCase = 3, Ordinal = 4, OrdinalIgnoreCase = 5 }
export enum MidpointRounding { ToEven = 0, AwayFromZero = 1, ToZero = 2, ToNegativeInfinity = 3, ToPositiveInfinity = 4 }
export enum DayOfWeek { Sunday = 0, Monday = 1, Tuesday = 2, Wednesday = 3, Thursday = 4, Friday = 5, Saturday = 6 }

export class CsKeyValuePair<K, V> {
  constructor(public Key: K, public Value: V) {}
  *[Symbol.iterator](): Iterator<K | V> { yield this.Key; yield this.Value; }
  ToString(): string { return `[${csStr(this.Key)}, ${csStr(this.Value)}]`; }
}

// ---------- equality, comparison, conversion to text ----------
export function csEquals(a: unknown, b: unknown): boolean {
  if (a === b) return true;
  if (a === null || a === undefined || b === null || b === undefined) return false;
  if (a instanceof Date && b instanceof Date) return a.getTime() === b.getTime();
  const x = a as { Equals?: (o: unknown) => boolean };
  return typeof x.Equals === "function" ? x.Equals(b) : false;
}
export function csCompare(a: unknown, b: unknown): number {
  if (a === b) return 0;
  if (a === null || a === undefined) return -1;
  if (b === null || b === undefined) return 1;
  if (typeof a === "number" && typeof b === "number") return a < b ? -1 : a > b ? 1 : 0;
  if (typeof a === "string" && typeof b === "string") return a < b ? -1 : a > b ? 1 : 0;
  if (typeof a === "boolean" && typeof b === "boolean") return Number(a) - Number(b);
  if (a instanceof Date && b instanceof Date) return a.getTime() - b.getTime();
  const x = a as { CompareTo?: (o: unknown) => number };
  if (typeof x.CompareTo === "function") return x.CompareTo(b);
  throw new InvalidOperationException("Failed to compare two elements in the array.");
}
export function csHashCode(x: unknown): number {
  const s = typeof x === "string" ? x : typeof x === "number" ? String(x) : csStr(x);
  let h = 0;
  for (let i = 0; i < s.length; i++) h = (Math.imul(h, 31) + s.charCodeAt(i)) | 0;
  return h;
}
export function csStr(x: unknown): string {
  if (x === null || x === undefined) return "";
  if (typeof x === "string") return x;
  if (typeof x === "boolean") return x ? "True" : "False";
  if (typeof x === "number") return String(x);
  if (x instanceof Date) return csFormatDate(x, "G");
  const o = x as { ToString?: () => string };
  if (typeof o.ToString === "function") return o.ToString();
  if (Array.isArray(x)) return "System.Object[]";
  return String(x);
}
export function csToString(x: unknown, fmt?: string): string {
  if (fmt !== undefined && x !== null && x !== undefined) return csFormatValue(x, fmt);
  return csStr(x);
}
export function csTypeName(x: unknown): string {
  return x === null || x === undefined ? "" : ((x as { constructor?: { name?: string } }).constructor?.name ?? typeof x);
}
export function csEnumName(e: object, v: number): string { return (e as Record<number, string>)[v] ?? String(v); }

// ---------- formatting ----------
function pad2(n: number): string { return n < 10 ? "0" + n : String(n); }
const monthNames = ["January", "February", "March", "April", "May", "June", "July", "August", "September", "October", "November", "December"];
const dayNames = ["Sunday", "Monday", "Tuesday", "Wednesday", "Thursday", "Friday", "Saturday"];
export function csFormatDate(d: Date, fmt: string): string {
  switch (fmt) {
    case "d": return `${d.getMonth() + 1}/${d.getDate()}/${d.getFullYear()}`;
    case "D": return `${dayNames[d.getDay()]}, ${monthNames[d.getMonth()]} ${d.getDate()}, ${d.getFullYear()}`;
    case "t": return `${d.getHours() % 12 === 0 ? 12 : d.getHours() % 12}:${pad2(d.getMinutes())} ${d.getHours() < 12 ? "AM" : "PM"}`;
    case "T": return `${d.getHours() % 12 === 0 ? 12 : d.getHours() % 12}:${pad2(d.getMinutes())}:${pad2(d.getSeconds())} ${d.getHours() < 12 ? "AM" : "PM"}`;
    case "G": return csFormatDate(d, "d") + " " + csFormatDate(d, "T");
    case "s": return `${d.getFullYear()}-${pad2(d.getMonth() + 1)}-${pad2(d.getDate())}T${pad2(d.getHours())}:${pad2(d.getMinutes())}:${pad2(d.getSeconds())}`;
    case "o": case "O": return d.toISOString();
    case "M": case "m": return `${monthNames[d.getMonth()]} ${d.getDate()}`;
    case "Y": case "y": return `${monthNames[d.getMonth()]} ${d.getFullYear()}`;
  }
  return fmt.replace(/yyyy|yy|MMMM|MMM|MM|M|dddd|ddd|dd|d|HH|H|hh|h|mm|m|ss|s|fff|tt/g, (t) => {
    switch (t) {
      case "yyyy": return String(d.getFullYear());
      case "yy": return pad2(d.getFullYear() % 100);
      case "MMMM": return monthNames[d.getMonth()];
      case "MMM": return monthNames[d.getMonth()].slice(0, 3);
      case "MM": return pad2(d.getMonth() + 1);
      case "M": return String(d.getMonth() + 1);
      case "dddd": return dayNames[d.getDay()];
      case "ddd": return dayNames[d.getDay()].slice(0, 3);
      case "dd": return pad2(d.getDate());
      case "d": return String(d.getDate());
      case "HH": return pad2(d.getHours());
      case "H": return String(d.getHours());
      case "hh": return pad2(d.getHours() % 12 === 0 ? 12 : d.getHours() % 12);
      case "h": return String(d.getHours() % 12 === 0 ? 12 : d.getHours() % 12);
      case "mm": return pad2(d.getMinutes());
      case "m": return String(d.getMinutes());
      case "ss": return pad2(d.getSeconds());
      case "s": return String(d.getSeconds());
      case "fff": return String(d.getMilliseconds()).padStart(3, "0");
      default: return d.getHours() < 12 ? "AM" : "PM";
    }
  });
}
function group(intPart: string): string { return intPart.replace(/\B(?=(\d{3})+(?!\d))/g, ","); }
function csFormatNumber(n: number, fmt: string): string {
  const m = /^([A-Za-z])(\d*)$/.exec(fmt);
  if (m) {
    const digits = m[2] === "" ? undefined : Number(m[2]);
    switch (m[1].toUpperCase()) {
      case "F": return n.toFixed(digits ?? 2);
      case "N": { const s = Math.abs(n).toFixed(digits ?? 2); const [i, f] = s.split("."); return (n < 0 ? "-" : "") + group(i) + (f ? "." + f : ""); }
      case "D": { const s = String(Math.trunc(Math.abs(n))).padStart(digits ?? 1, "0"); return (n < 0 ? "-" : "") + s; }
      case "E": return n.toExponential(digits ?? 6).replace(/e([+-])(\d)$/, "E$10$2").replace(/e([+-])(\d\d)$/, "E$10$2").replace("e", "E");
      case "P": return (n * 100).toFixed(digits ?? 2) + " %";
      case "C": { const s = Math.abs(n).toFixed(digits ?? 2); const [i, f] = s.split("."); return (n < 0 ? "-" : "") + "$" + group(i) + (f ? "." + f : ""); }
      case "X": return Math.trunc(n).toString(16)[m[1] === "x" ? "toString" : "toUpperCase"]().padStart(digits ?? 0, "0");
      case "G": return String(n);
    }
  }
  // custom pattern: 0 # . , %
  const pct = fmt.includes("%");
  const v = pct ? n * 100 : n;
  const [intPat, fracPat = ""] = fmt.replace("%", "").split(".");
  const fracDigits = (fracPat.match(/[0#]/g) ?? []).length;
  const minFrac = (fracPat.match(/0/g) ?? []).length;
  let s = Math.abs(v).toFixed(fracDigits);
  let [i, f = ""] = s.split(".");
  while (f.length > minFrac && f.endsWith("0")) f = f.slice(0, -1);
  const minInt = (intPat.match(/0/g) ?? []).length;
  i = i.padStart(minInt, "0");
  if (i === "0" && minInt === 0) i = "";
  if (intPat.includes(",")) i = group(i);
  s = i + (f ? "." + f : "");
  return (v < 0 ? "-" : "") + s + (pct ? "%" : "");
}
export function csFormatValue(x: unknown, fmt?: string, align?: number): string {
  let s: string;
  if (x === null || x === undefined) s = "";
  else if (fmt === undefined || fmt === "") s = csStr(x);
  else if (typeof x === "number") s = csFormatNumber(x, fmt);
  else if (x instanceof Date) s = csFormatDate(x, fmt);
  else {
    const o = x as { ToString?: (f?: string) => string };
    s = typeof o.ToString === "function" ? o.ToString(fmt) : csStr(x);
  }
  if (align === undefined) return s;
  return align < 0 ? s.padEnd(-align) : s.padStart(align);
}
export function csFormat(fmt: string, ...args: unknown[]): string {
  return fmt.replace(/\{\{|\}\}|\{(\d+)(?:,(-?\d+))?(?::([^}]*))?\}/g, (t, i?: string, a?: string, f?: string) => {
    if (t === "{{") return "{";
    if (t === "}}") return "}";
    const idx = Number(i);
    if (idx >= args.length) throw new FormatException("Index (zero based) must be greater than or equal to zero and less than the size of the argument list.");
    return csFormatValue(args[idx], f, a === undefined ? undefined : Number(a));
  });
}

// ---------- integer arithmetic ----------
export function csIntDiv(a: number, b: number): number {
  if (b === 0) throw new DivideByZeroException("Attempted to divide by zero.");
  return Math.trunc(a / b);
}
export function csIntMod(a: number, b: number): number {
  if (b === 0) throw new DivideByZeroException("Attempted to divide by zero.");
  return a % b;
}
export function csMathRound(x: number, digitsOrMode?: number, mode?: number): number {
  let digits = 0;
  let m = MidpointRounding.ToEven;
  if (mode !== undefined) { digits = digitsOrMode ?? 0; m = mode; }
  else if (digitsOrMode !== undefined) {
    // Round(x, MidpointRounding) and Round(x, digits) look alike: a MidpointRounding value is 0..4, a digit count 0..15
    digits = digitsOrMode;
  }
  const f = Math.pow(10, digits);
  const v = x * f;
  const fl = Math.floor(v);
  const diff = v - fl;
  let r: number;
  if (Math.abs(diff - 0.5) > 1e-9) r = Math.round(v);
  else if (m === MidpointRounding.AwayFromZero) r = v < 0 ? fl : fl + 1;
  else r = fl % 2 === 0 ? fl : fl + 1;
  return r / f;
}
export function csSign(x: number): number { return x > 0 ? 1 : x < 0 ? -1 : 0; }
export function csClamp(x: number, lo: number, hi: number): number { return x < lo ? lo : x > hi ? hi : x; }

// ---------- parsing and Convert ----------
export function csParseInt(s: string): number {
  const t = (s ?? "").trim();
  if (!/^[+-]?\d+$/.test(t)) throw new FormatException("The input string '" + s + "' was not in a correct format.");
  return Number(t);
}
export function csParseDouble(s: string): number {
  const t = (s ?? "").trim();
  if (t === "" || isNaN(Number(t))) throw new FormatException("The input string '" + s + "' was not in a correct format.");
  return Number(t);
}
export function csTryParseInt(s: string, r: Ref<number>): boolean {
  const t = (s ?? "").trim();
  if (!/^[+-]?\d+$/.test(t)) { r.value = 0; return false; }
  r.value = Number(t);
  return true;
}
export function csTryParseDouble(s: string, r: Ref<number>): boolean {
  const t = (s ?? "").trim();
  if (t === "" || isNaN(Number(t))) { r.value = 0; return false; }
  r.value = Number(t);
  return true;
}
export function csParseBool(s: string): boolean {
  const t = (s ?? "").trim().toLowerCase();
  if (t === "true") return true;
  if (t === "false") return false;
  throw new FormatException("String '" + s + "' was not recognized as a valid Boolean.");
}
export function csToInt(x: unknown): number {
  if (typeof x === "number") return csMathRound(x, 0);
  if (typeof x === "string") return csParseInt(x);
  if (typeof x === "boolean") return x ? 1 : 0;
  if (x === null || x === undefined) return 0;
  throw new InvalidCastException("Invalid cast.");
}
export function csToDouble(x: unknown): number {
  if (typeof x === "number") return x;
  if (typeof x === "string") return csParseDouble(x);
  if (typeof x === "boolean") return x ? 1 : 0;
  if (x === null || x === undefined) return 0;
  throw new InvalidCastException("Invalid cast.");
}
export function csToBool(x: unknown): boolean {
  if (typeof x === "boolean") return x;
  if (typeof x === "string") return csParseBool(x);
  if (typeof x === "number") return x !== 0;
  return false;
}
export function csParseDate(s: string): Date {
  const d = new Date(s);
  if (isNaN(d.getTime())) throw new FormatException("String '" + s + "' was not recognized as a valid DateTime.");
  return d;
}

// ---------- strings ----------
export function csTrim(s: string, chars?: string | string[]): string {
  if (chars === undefined) return s.trim();
  const set = typeof chars === "string" ? chars : chars.join("");
  let a = 0, b = s.length;
  while (a < b && set.includes(s[a])) a++;
  while (b > a && set.includes(s[b - 1])) b--;
  return s.slice(a, b);
}
export function csTrimStart(s: string, chars?: string | string[]): string {
  if (chars === undefined) return s.trimStart();
  const set = typeof chars === "string" ? chars : chars.join("");
  let a = 0;
  while (a < s.length && set.includes(s[a])) a++;
  return s.slice(a);
}
export function csTrimEnd(s: string, chars?: string | string[]): string {
  if (chars === undefined) return s.trimEnd();
  const set = typeof chars === "string" ? chars : chars.join("");
  let b = s.length;
  while (b > 0 && set.includes(s[b - 1])) b--;
  return s.slice(0, b);
}
export function csSplit(s: string, sep?: string | string[] | null, options?: number): string[] {
  let parts: string[];
  if (sep === undefined || sep === null || (Array.isArray(sep) && sep.length === 0)) parts = s.split(/\s+/);
  else if (typeof sep === "string") parts = sep === "" ? [s] : s.split(sep);
  else parts = s.split(new RegExp(sep.map((x) => x.replace(/[.*+?^${}()|[\]\\]/g, "\\$&")).join("|")));
  if ((options ?? 0) & StringSplitOptions.TrimEntries) parts = parts.map((p) => p.trim());
  if ((options ?? 0) & StringSplitOptions.RemoveEmptyEntries) parts = parts.filter((p) => p !== "");
  return parts;
}
export function csJoin(sep: string, ...items: unknown[]): string {
  const list: unknown[] = items.length === 1 && items[0] !== null && typeof items[0] === "object" && Symbol.iterator in (items[0] as object) ? [...(items[0] as Iterable<unknown>)] : items;
  return list.map((x) => csStr(x)).join(sep);
}
export function csConcat(...items: unknown[]): string { return items.map((x) => csStr(x)).join(""); }
export function csIsNullOrWhiteSpace(s: string | null | undefined): boolean { return s === null || s === undefined || s.trim() === ""; }
export function csStringCompare(a: string | null, b: string | null, ignoreCase?: boolean | number): number {
  const ic = ignoreCase === true || ignoreCase === StringComparison.OrdinalIgnoreCase || ignoreCase === StringComparison.CurrentCultureIgnoreCase || ignoreCase === StringComparison.InvariantCultureIgnoreCase;
  return csCompare(ic && a ? a.toLowerCase() : a, ic && b ? b.toLowerCase() : b);
}
export function csStringEquals(a: string | null, b: string | null, cmp?: number): boolean {
  if (cmp === StringComparison.OrdinalIgnoreCase || cmp === StringComparison.CurrentCultureIgnoreCase || cmp === StringComparison.InvariantCultureIgnoreCase) return (a ?? null)?.toLowerCase() === (b ?? null)?.toLowerCase();
  return a === b;
}
export function csContains(s: string, v: string, cmp?: number): boolean {
  return cmp === StringComparison.OrdinalIgnoreCase || cmp === StringComparison.CurrentCultureIgnoreCase ? s.toLowerCase().includes(v.toLowerCase()) : s.includes(v);
}
export function csRepeat(c: string, n: number): string { return c.repeat(n); }
export function csRemove(s: string, start: number, count?: number): string { return count === undefined ? s.slice(0, start) : s.slice(0, start) + s.slice(start + count); }
export function csInsert(s: string, at: number, v: string): string { return s.slice(0, at) + v + s.slice(at); }
export function csSubstring(s: string, start: number, length?: number): string {
  if (start < 0 || start > s.length || (length !== undefined && (length < 0 || start + length > s.length))) throw new ArgumentOutOfRangeException("startIndex");
  return length === undefined ? s.slice(start) : s.substr(start, length);
}
export function csIndexOf(s: string, v: string, start?: number): number { return s.indexOf(v, start); }
export function csCharCode(c: string): number { return c.charCodeAt(0); }
export function csIsDigit(c: string): boolean { return /^\d$/.test(c); }
export function csIsLetter(c: string): boolean { return /^\p{L}$/u.test(c); }
export function csIsLetterOrDigit(c: string): boolean { return /^[\p{L}\d]$/u.test(c); }
export function csIsUpper(c: string): boolean { return /^\p{Lu}$/u.test(c); }
export function csIsLower(c: string): boolean { return /^\p{Ll}$/u.test(c); }
export function csIsWhiteSpace(c: string): boolean { return /^\s$/.test(c); }
export function csIsPunctuation(c: string): boolean { return /^\p{P}$/u.test(c); }

// ---------- arrays ----------
export function csNewArray<T>(n: number, v: T): T[] { return new Array<T>(n).fill(v); }
export function csNewArrayWith<T>(n: number, make: () => T): T[] { const a: T[] = []; for (let i = 0; i < n; i++) a.push(make()); return a; }
export function csNewArrayND<T>(dims: number[], v: T): any {
  if (dims.length === 1) return csNewArray(dims[0], v);
  const a: unknown[] = [];
  for (let i = 0; i < dims[0]; i++) a.push(csNewArrayND(dims.slice(1), v));
  return a;
}
export function csArraySort<T>(a: T[], cmp?: (x: T, y: T) => number): void { a.sort(cmp ?? csCompare); }
export function csArrayReverse<T>(a: T[]): void { a.reverse(); }
export function csArrayIndexOf<T>(a: T[], v: T): number { return a.findIndex((x) => csEquals(x, v)); }
export function csArrayCopy<T>(src: T[], dst: T[], len: number): void { for (let i = 0; i < len; i++) dst[i] = src[i]; }
export function csArrayResize<T>(r: Ref<T[]>, n: number, def?: T): void {
  const a = r.value ?? [];
  const b = a.slice(0, n);
  while (b.length < n) b.push(def as T);
  r.value = b;
}
export function csArrayClear<T>(a: T[], start: number, len: number, def?: T): void { for (let i = start; i < start + len; i++) a[i] = def as T; }

// ---------- delegates, events, binding ----------
export class CsEvent<A extends unknown[]> {
  private handlers: Array<(...a: A) => void> = [];
  add(h: (...a: A) => void): void { this.handlers.push(h); }
  remove(h: (...a: A) => void): void { const i = this.handlers.lastIndexOf(h); if (i >= 0) this.handlers.splice(i, 1); }
  Invoke(...a: A): void { for (const h of [...this.handlers]) h(...a); }
  get HasHandlers(): boolean { return this.handlers.length > 0; }
}
const bound = new WeakMap<object, Map<string, unknown>>();
/** A stable bound method (the same function every time), so `-=` finds what `+=` added. */
export function csBind(obj: object, name: string): any {
  let m = bound.get(obj);
  if (!m) { m = new Map(); bound.set(obj, m); }
  let f = m.get(name);
  if (!f) { f = ((obj as any)[name] as (...a: unknown[]) => unknown).bind(obj); m.set(name, f); }
  return f;
}
export function csCombine(a: any, b: any): any {
  if (!a) return b;
  if (!b) return a;
  const parts: any[] = [...(a.$parts ?? [a]), ...(b.$parts ?? [b])];
  const f: any = (...args: unknown[]): unknown => { let r: unknown; for (const p of parts) r = p(...args); return r; };
  f.$parts = parts;
  return f;
}
export function csRemoveDelegate(a: any, b: any): any {
  if (!a || !b) return a;
  const parts: any[] = [...(a.$parts ?? [a])];
  const i = parts.lastIndexOf(b);
  if (i >= 0) parts.splice(i, 1);
  if (parts.length === 0) return null;
  if (parts.length === 1) return parts[0];
  const f: any = (...args: unknown[]): unknown => { let r: unknown; for (const p of parts) r = p(...args); return r; };
  f.$parts = parts;
  return f;
}

// ---------- type tests and copies ----------
export function csImplements(x: unknown, iface: string): boolean {
  const list = (x as { constructor?: { $ifaces?: string[] } } | null | undefined)?.constructor?.$ifaces;
  return list !== undefined && list.includes(iface);
}
export function csAs<T>(x: unknown, ctor: abstract new (...a: any[]) => T): T | null { return x instanceof ctor ? (x as T) : null; }
export function csClone<T>(x: T): T { return Object.assign(Object.create(Object.getPrototypeOf(x as object)), x) as T; }
export function csNewGuid(): string {
  const c = (globalThis as { crypto?: { randomUUID?: () => string } }).crypto;
  if (c?.randomUUID) return c.randomUUID();
  return "xxxxxxxx-xxxx-4xxx-yxxx-xxxxxxxxxxxx".replace(/[xy]/g, (ch) => { const r = (Math.random() * 16) | 0; return (ch === "x" ? r : (r & 3) | 8).toString(16); });
}
export function csDelay(ms: number): Promise<void> { return new Promise<void>((r) => setTimeout(r, ms)); }

// ---------- dates (TimeSpan is a number of milliseconds) ----------
export function csAddDays(d: Date, n: number): Date { const r = new Date(d.getTime()); r.setDate(r.getDate() + n); return r; }
export function csAddMonths(d: Date, n: number): Date { const r = new Date(d.getTime()); r.setMonth(r.getMonth() + n); return r; }
export function csAddYears(d: Date, n: number): Date { const r = new Date(d.getTime()); r.setFullYear(r.getFullYear() + n); return r; }
export function csAddMs(d: Date, ms: number): Date { return new Date(d.getTime() + ms); }
export function csDateDiff(a: Date, b: Date): number { return a.getTime() - b.getTime(); }
export function csToday(): Date { const d = new Date(); d.setHours(0, 0, 0, 0); return d; }
export function csNewDate(y: number, mo: number, d: number, h = 0, mi = 0, s = 0, ms = 0): Date { return new Date(y, mo - 1, d, h, mi, s, ms); }
export function csDaysInMonth(y: number, m: number): number { return new Date(y, m, 0).getDate(); }

// ---------- collections ----------
export class CsList<T> implements Iterable<T> {
  protected items: T[];
  constructor(src?: Iterable<T> | number | null) { this.items = typeof src === "number" || src === undefined || src === null ? [] : [...src]; }
  [Symbol.iterator](): Iterator<T> { return this.items[Symbol.iterator](); }
  get Count(): number { return this.items.length; }
  get_Item(i: number): T { if (i < 0 || i >= this.items.length) throw new ArgumentOutOfRangeException("Index was out of range."); return this.items[i]; }
  set_Item(i: number, v: T): void { if (i < 0 || i >= this.items.length) throw new ArgumentOutOfRangeException("Index was out of range."); this.items[i] = v; }
  Add(v: T): void { this.items.push(v); }
  AddRange(vs: Iterable<T>): void { for (const v of vs) this.items.push(v); }
  Insert(i: number, v: T): void { if (i < 0 || i > this.items.length) throw new ArgumentOutOfRangeException("Index must be within the bounds of the List."); this.items.splice(i, 0, v); }
  InsertRange(i: number, vs: Iterable<T>): void { this.items.splice(i, 0, ...vs); }
  Remove(v: T): boolean { const i = this.IndexOf(v); if (i < 0) return false; this.items.splice(i, 1); return true; }
  RemoveAt(i: number): void { if (i < 0 || i >= this.items.length) throw new ArgumentOutOfRangeException("Index was out of range."); this.items.splice(i, 1); }
  RemoveAll(p: (x: T) => boolean): number { const n = this.items.length; this.items = this.items.filter((x) => !p(x)); return n - this.items.length; }
  RemoveRange(i: number, n: number): void { this.items.splice(i, n); }
  Clear(): void { this.items = []; }
  Contains(v: T): boolean { return this.IndexOf(v) >= 0; }
  IndexOf(v: T): number { return this.items.findIndex((x) => csEquals(x, v)); }
  LastIndexOf(v: T): number { for (let i = this.items.length - 1; i >= 0; i--) if (csEquals(this.items[i], v)) return i; return -1; }
  Sort(cmp?: (a: T, b: T) => number): void { this.items.sort(cmp ?? csCompare); }
  Reverse(): void { this.items.reverse(); }
  ToArray(): T[] { return [...this.items]; }
  ToList(): CsList<T> { return new CsList<T>(this.items); }
  GetRange(i: number, n: number): CsList<T> { return new CsList<T>(this.items.slice(i, i + n)); }
  Find(p: (x: T) => boolean): T { return this.items.find(p) as T; }
  FindAll(p: (x: T) => boolean): CsList<T> { return new CsList<T>(this.items.filter(p)); }
  FindIndex(p: (x: T) => boolean): number { return this.items.findIndex(p); }
  FindLast(p: (x: T) => boolean): T { for (let i = this.items.length - 1; i >= 0; i--) if (p(this.items[i])) return this.items[i]; return undefined as unknown as T; }
  Exists(p: (x: T) => boolean): boolean { return this.items.some(p); }
  TrueForAll(p: (x: T) => boolean): boolean { return this.items.every(p); }
  ForEach(f: (x: T) => void): void { for (const x of [...this.items]) f(x); }
  CopyTo(dst: T[]): void { for (let i = 0; i < this.items.length; i++) dst[i] = this.items[i]; }
  ToString(): string { return "System.Collections.Generic.List"; }
  // ----- LINQ (eager) -----
  Where(p: (x: T, i: number) => boolean): CsList<T> { return new CsList<T>(this.items.filter((x, i) => p(x, i))); }
  Select<R>(f: (x: T, i: number) => R): CsList<R> { return new CsList<R>(this.items.map((x, i) => f(x, i))); }
  SelectMany<R>(f: (x: T) => Iterable<R>): CsList<R> { const r: R[] = []; for (const x of this.items) for (const y of f(x)) r.push(y); return new CsList<R>(r); }
  OrderBy<K>(k: (x: T) => K): CsOrdered<T> { return new CsOrdered<T>(this.items, [(a, b) => csCompare(k(a), k(b))]); }
  OrderByDescending<K>(k: (x: T) => K): CsOrdered<T> { return new CsOrdered<T>(this.items, [(a, b) => csCompare(k(b), k(a))]); }
  Reversed(): CsList<T> { return new CsList<T>([...this.items].reverse()); }
  First(p?: (x: T) => boolean): T { const r = p ? this.items.find(p) : this.items[0]; if (p ? r === undefined && !this.items.some(p) : this.items.length === 0) throw new InvalidOperationException("Sequence contains no matching element"); return r as T; }
  FirstOrDefault(p?: (x: T) => boolean): T { return (p ? this.items.find(p) : this.items[0]) as T; }
  Last(p?: (x: T) => boolean): T { const a = p ? this.items.filter(p) : this.items; if (a.length === 0) throw new InvalidOperationException("Sequence contains no matching element"); return a[a.length - 1]; }
  LastOrDefault(p?: (x: T) => boolean): T { const a = p ? this.items.filter(p) : this.items; return a[a.length - 1] as T; }
  Single(p?: (x: T) => boolean): T { const a = p ? this.items.filter(p) : this.items; if (a.length !== 1) throw new InvalidOperationException(a.length === 0 ? "Sequence contains no matching element" : "Sequence contains more than one matching element"); return a[0]; }
  SingleOrDefault(p?: (x: T) => boolean): T { const a = p ? this.items.filter(p) : this.items; if (a.length > 1) throw new InvalidOperationException("Sequence contains more than one matching element"); return a[0] as T; }
  ElementAt(i: number): T { return this.get_Item(i); }
  Any(p?: (x: T) => boolean): boolean { return p ? this.items.some(p) : this.items.length > 0; }
  All(p: (x: T) => boolean): boolean { return this.items.every(p); }
  Count_(p?: (x: T) => boolean): number { return p ? this.items.filter(p).length : this.items.length; }
  Sum(f?: (x: T) => number): number { let s = 0; for (const x of this.items) s += f ? f(x) : (x as unknown as number); return s; }
  Average(f?: (x: T) => number): number { if (this.items.length === 0) throw new InvalidOperationException("Sequence contains no elements"); return this.Sum(f) / this.items.length; }
  Max<R = T>(f?: (x: T) => R): R { if (this.items.length === 0) throw new InvalidOperationException("Sequence contains no elements"); let m = f ? f(this.items[0]) : (this.items[0] as unknown as R); for (const x of this.items) { const v = f ? f(x) : (x as unknown as R); if (csCompare(v, m) > 0) m = v; } return m; }
  Min<R = T>(f?: (x: T) => R): R { if (this.items.length === 0) throw new InvalidOperationException("Sequence contains no elements"); let m = f ? f(this.items[0]) : (this.items[0] as unknown as R); for (const x of this.items) { const v = f ? f(x) : (x as unknown as R); if (csCompare(v, m) < 0) m = v; } return m; }
  Distinct(): CsList<T> { const r: T[] = []; for (const x of this.items) if (!r.some((y) => csEquals(x, y))) r.push(x); return new CsList<T>(r); }
  Take(n: number): CsList<T> { return new CsList<T>(this.items.slice(0, Math.max(0, n))); }
  Skip(n: number): CsList<T> { return new CsList<T>(this.items.slice(Math.max(0, n))); }
  TakeWhile(p: (x: T) => boolean): CsList<T> { const r: T[] = []; for (const x of this.items) { if (!p(x)) break; r.push(x); } return new CsList<T>(r); }
  SkipWhile(p: (x: T) => boolean): CsList<T> { let i = 0; while (i < this.items.length && p(this.items[i])) i++; return new CsList<T>(this.items.slice(i)); }
  Concat(o: Iterable<T>): CsList<T> { return new CsList<T>([...this.items, ...o]); }
  Union(o: Iterable<T>): CsList<T> { return new CsList<T>([...this.items, ...o]).Distinct(); }
  Intersect(o: Iterable<T>): CsList<T> { const b = [...o]; return new CsList<T>(this.items.filter((x) => b.some((y) => csEquals(x, y)))).Distinct(); }
  Except(o: Iterable<T>): CsList<T> { const b = [...o]; return new CsList<T>(this.items.filter((x) => !b.some((y) => csEquals(x, y)))).Distinct(); }
  Aggregate<A>(seed: A, f: (acc: A, x: T) => A): A { let a = seed; for (const x of this.items) a = f(a, x); return a; }
  ToDictionary<K, V = T>(k: (x: T) => K, v?: (x: T) => V): CsDictionary<K, V> { const d = new CsDictionary<K, V>(); for (const x of this.items) d.Add(k(x), v ? v(x) : (x as unknown as V)); return d; }
  GroupBy<K>(k: (x: T) => K): CsList<CsGrouping<K, T>> {
    const g = new CsDictionary<K, CsGrouping<K, T>>();
    for (const x of this.items) { const key = k(x); const r = new Ref1<CsGrouping<K, T>>(); if (!g.TryGetValue(key, r)) { r.value = new CsGrouping<K, T>(key); g.Add(key, r.value); } r.value.Add(x); }
    return new CsList<CsGrouping<K, T>>(g.Values);
  }
}
class Ref1<T> implements Ref<T> { value: T = undefined as unknown as T; }
export class CsGrouping<K, T> extends CsList<T> { constructor(public Key: K) { super(); } }
export class CsOrdered<T> extends CsList<T> {
  private source: T[];
  private cmps: Array<(a: T, b: T) => number>;
  constructor(source: T[], cmps: Array<(a: T, b: T) => number>) {
    super([...source].sort((a, b) => { for (const c of cmps) { const r = c(a, b); if (r !== 0) return r; } return 0; }));
    this.source = source;
    this.cmps = cmps;
  }
  ThenBy<K>(k: (x: T) => K): CsOrdered<T> { return new CsOrdered<T>(this.source, [...this.cmps, (a, b) => csCompare(k(a), k(b))]); }
  ThenByDescending<K>(k: (x: T) => K): CsOrdered<T> { return new CsOrdered<T>(this.source, [...this.cmps, (a, b) => csCompare(k(b), k(a))]); }
}
/** Any iterable (array, list, set, string, generator) as a CsList, so LINQ members can be called on it. */
export function csAsList<L extends CsList<any>>(x: L): L;
export function csAsList<T>(x: Iterable<T> | null | undefined): CsList<T>;
export function csAsList<T>(x: Iterable<T> | null | undefined): CsList<T> {
  if (x === null || x === undefined) throw new ArgumentNullException("source");
  return x instanceof CsList ? x : new CsList<T>(x);
}
export function csFromGen<T>(g: Iterable<T>): CsList<T> { return new CsList<T>(g); }
export function csFill<T, C extends { Add(v: T): unknown }>(c: C, items: T[]): C { for (const i of items) c.Add(i); return c; }
export function csFillDict<K, V>(d: CsDictionary<K, V>, pairs: Array<[K, V]>): CsDictionary<K, V> { for (const [k, v] of pairs) d.set_Item(k, v); return d; }

function csKey(k: unknown): unknown { return k instanceof Date ? "\u0000d" + k.getTime() : k; }
/** A string comparer given to a dictionary / set: StringComparer.OrdinalIgnoreCase -> "ignoreCase". */
export type CsComparer = "ordinal" | "ignoreCase";
export class CsDictionary<K, V> implements Iterable<CsKeyValuePair<K, V>> {
  private map = new Map<unknown, CsKeyValuePair<K, V>>();
  private ci = false;
  private k(x: unknown): unknown { return this.ci && typeof x === "string" ? x.toLowerCase() : csKey(x); }
  constructor(src?: Iterable<CsKeyValuePair<K, V>> | number | CsComparer | null, cmp?: CsComparer) { this.ci = src === "ignoreCase" || cmp === "ignoreCase"; if (src && typeof src !== "number" && typeof src !== "string") for (const p of src) this.map.set(this.k(p.Key), new CsKeyValuePair(p.Key, p.Value)); }
  [Symbol.iterator](): Iterator<CsKeyValuePair<K, V>> { return [...this.map.values()][Symbol.iterator](); }
  get Count(): number { return this.map.size; }
  get Keys(): CsList<K> { return new CsList<K>([...this.map.values()].map((p) => p.Key)); }
  get Values(): CsList<V> { return new CsList<V>([...this.map.values()].map((p) => p.Value)); }
  get_Item(k: K): V { const p = this.map.get(this.k(k)); if (!p) throw new KeyNotFoundException("The given key '" + csStr(k) + "' was not present in the dictionary."); return p.Value; }
  set_Item(k: K, v: V): void { const p = this.map.get(this.k(k)); if (p) p.Value = v; else this.map.set(this.k(k), new CsKeyValuePair(k, v)); }
  Add(k: K, v: V): void { if (this.map.has(this.k(k))) throw new ArgumentException("An item with the same key has already been added. Key: " + csStr(k)); this.map.set(this.k(k), new CsKeyValuePair(k, v)); }
  TryAdd(k: K, v: V): boolean { if (this.map.has(this.k(k))) return false; this.map.set(this.k(k), new CsKeyValuePair(k, v)); return true; }
  ContainsKey(k: K): boolean { return this.map.has(this.k(k)); }
  ContainsValue(v: V): boolean { for (const p of this.map.values()) if (csEquals(p.Value, v)) return true; return false; }
  TryGetValue(k: K, r: Ref<V>): boolean { const p = this.map.get(this.k(k)); if (!p) { r.value = undefined as unknown as V; return false; } r.value = p.Value; return true; }
  GetValueOrDefault(k: K, d?: V): V { const p = this.map.get(this.k(k)); return p ? p.Value : (d as V); }
  Remove(k: K): boolean { return this.map.delete(this.k(k)); }
  Clear(): void { this.map.clear(); }
  ToString(): string { return "System.Collections.Generic.Dictionary"; }
}
export class CsHashSet<T> implements Iterable<T> {
  private map = new Map<unknown, T>();
  private ci = false;
  private k(x: unknown): unknown { return this.ci && typeof x === "string" ? x.toLowerCase() : csKey(x); }
  constructor(src?: Iterable<T> | CsComparer | null, cmp?: CsComparer) { this.ci = src === "ignoreCase" || cmp === "ignoreCase"; if (src && typeof src !== "string") for (const x of src) this.map.set(this.k(x), x); }
  [Symbol.iterator](): Iterator<T> { return [...this.map.values()][Symbol.iterator](); }
  get Count(): number { return this.map.size; }
  Add(v: T): boolean { if (this.map.has(this.k(v))) return false; this.map.set(this.k(v), v); return true; }
  Contains(v: T): boolean { return this.map.has(this.k(v)); }
  Remove(v: T): boolean { return this.map.delete(this.k(v)); }
  Clear(): void { this.map.clear(); }
  UnionWith(o: Iterable<T>): void { for (const x of o) this.Add(x); }
  IntersectWith(o: Iterable<T>): void { const b = new CsHashSet<T>(o); for (const x of [...this]) if (!b.Contains(x)) this.Remove(x); }
  ExceptWith(o: Iterable<T>): void { for (const x of o) this.Remove(x); }
  Overlaps(o: Iterable<T>): boolean { for (const x of o) if (this.Contains(x)) return true; return false; }
  IsSubsetOf(o: Iterable<T>): boolean { const b = new CsHashSet<T>(o); for (const x of this) if (!b.Contains(x)) return false; return true; }
  ToArray(): T[] { return [...this.map.values()]; }
}
export class CsQueue<T> implements Iterable<T> {
  private items: T[] = [];
  constructor(src?: Iterable<T> | null) { if (src) this.items = [...src]; }
  [Symbol.iterator](): Iterator<T> { return this.items[Symbol.iterator](); }
  get Count(): number { return this.items.length; }
  Enqueue(v: T): void { this.items.push(v); }
  Dequeue(): T { if (this.items.length === 0) throw new InvalidOperationException("Queue empty."); return this.items.shift() as T; }
  Peek(): T { if (this.items.length === 0) throw new InvalidOperationException("Queue empty."); return this.items[0]; }
  TryDequeue(r: Ref<T>): boolean { if (this.items.length === 0) return false; r.value = this.items.shift() as T; return true; }
  Contains(v: T): boolean { return this.items.some((x) => csEquals(x, v)); }
  Clear(): void { this.items = []; }
  ToArray(): T[] { return [...this.items]; }
}
export class CsStack<T> implements Iterable<T> {
  private items: T[] = [];
  constructor(src?: Iterable<T> | null) { if (src) this.items = [...src]; }
  [Symbol.iterator](): Iterator<T> { return [...this.items].reverse()[Symbol.iterator](); }
  get Count(): number { return this.items.length; }
  Push(v: T): void { this.items.push(v); }
  Pop(): T { if (this.items.length === 0) throw new InvalidOperationException("Stack empty."); return this.items.pop() as T; }
  Peek(): T { if (this.items.length === 0) throw new InvalidOperationException("Stack empty."); return this.items[this.items.length - 1]; }
  TryPop(r: Ref<T>): boolean { if (this.items.length === 0) return false; r.value = this.items.pop() as T; return true; }
  Contains(v: T): boolean { return this.items.some((x) => csEquals(x, v)); }
  Clear(): void { this.items = []; }
  ToArray(): T[] { return [...this.items].reverse(); }
}
export class CsLinkedListNode<T> {
  Next: CsLinkedListNode<T> | null = null;
  Previous: CsLinkedListNode<T> | null = null;
  List: CsLinkedList<T> | null = null;
  constructor(public Value: T) {}
}
export class CsLinkedList<T> implements Iterable<T> {
  First: CsLinkedListNode<T> | null = null;
  Last: CsLinkedListNode<T> | null = null;
  private count = 0;
  constructor(src?: Iterable<T> | null) { if (src) for (const x of src) this.AddLast(x); }
  *[Symbol.iterator](): Iterator<T> { for (let n = this.First; n; n = n.Next) yield n.Value; }
  get Count(): number { return this.count; }
  private link(node: CsLinkedListNode<T>, prev: CsLinkedListNode<T> | null, next: CsLinkedListNode<T> | null): CsLinkedListNode<T> {
    node.Previous = prev; node.Next = next; node.List = this;
    if (prev) prev.Next = node; else this.First = node;
    if (next) next.Previous = node; else this.Last = node;
    this.count++;
    return node;
  }
  AddFirst(v: T | CsLinkedListNode<T>): CsLinkedListNode<T> { return this.link(v instanceof CsLinkedListNode ? v : new CsLinkedListNode(v), null, this.First); }
  AddLast(v: T | CsLinkedListNode<T>): CsLinkedListNode<T> { return this.link(v instanceof CsLinkedListNode ? v : new CsLinkedListNode(v), this.Last, null); }
  AddBefore(at: CsLinkedListNode<T>, v: T | CsLinkedListNode<T>): CsLinkedListNode<T> { return this.link(v instanceof CsLinkedListNode ? v : new CsLinkedListNode(v), at.Previous, at); }
  AddAfter(at: CsLinkedListNode<T>, v: T | CsLinkedListNode<T>): CsLinkedListNode<T> { return this.link(v instanceof CsLinkedListNode ? v : new CsLinkedListNode(v), at, at.Next); }
  Find(v: T): CsLinkedListNode<T> | null { for (let n = this.First; n; n = n.Next) if (csEquals(n.Value, v)) return n; return null; }
  FindLast(v: T): CsLinkedListNode<T> | null { for (let n = this.Last; n; n = n.Previous) if (csEquals(n.Value, v)) return n; return null; }
  Contains(v: T): boolean { return this.Find(v) !== null; }
  Remove(v: T | CsLinkedListNode<T>): boolean {
    const n = v instanceof CsLinkedListNode ? v : this.Find(v);
    if (!n || n.List !== this) return false;
    if (n.Previous) n.Previous.Next = n.Next; else this.First = n.Next;
    if (n.Next) n.Next.Previous = n.Previous; else this.Last = n.Previous;
    n.Next = n.Previous = null; n.List = null; this.count--;
    return true;
  }
  RemoveFirst(): void { if (!this.First) throw new InvalidOperationException("The LinkedList is empty."); this.Remove(this.First); }
  RemoveLast(): void { if (!this.Last) throw new InvalidOperationException("The LinkedList is empty."); this.Remove(this.Last); }
  Clear(): void { this.First = this.Last = null; this.count = 0; }
  ToArray(): T[] { return [...this]; }
}
export class CsStringBuilder {
  private s: string;
  constructor(init?: string | number) { this.s = typeof init === "string" ? init : ""; }
  get Length(): number { return this.s.length; }
  set Length(n: number) { this.s = n <= this.s.length ? this.s.slice(0, n) : this.s.padEnd(n, "\0"); }
  Append(x: unknown, repeat?: number): CsStringBuilder { this.s += repeat === undefined ? csStr(x) : csStr(x).repeat(repeat); return this; }
  AppendLine(x?: unknown): CsStringBuilder { this.s += csStr(x) + "\n"; return this; }
  AppendFormat(f: string, ...a: unknown[]): CsStringBuilder { this.s += csFormat(f, ...a); return this; }
  Insert(i: number, v: unknown): CsStringBuilder { this.s = this.s.slice(0, i) + csStr(v) + this.s.slice(i); return this; }
  Remove(i: number, n: number): CsStringBuilder { this.s = this.s.slice(0, i) + this.s.slice(i + n); return this; }
  Replace(a: string, b: string): CsStringBuilder { this.s = this.s.split(a).join(b); return this; }
  Clear(): CsStringBuilder { this.s = ""; return this; }
  get_Item(i: number): string { return this.s[i]; }
  ToString(): string { return this.s; }
}
export class CsRandom {
  private state: number | null;
  constructor(seed?: number) { this.state = seed === undefined ? null : seed >>> 0; }
  private next01(): number {
    if (this.state === null) return Math.random();
    this.state = (this.state + 0x6d2b79f5) >>> 0;
    let t = this.state;
    t = Math.imul(t ^ (t >>> 15), t | 1);
    t ^= t + Math.imul(t ^ (t >>> 7), t | 61);
    return ((t ^ (t >>> 14)) >>> 0) / 4294967296;
  }
  Next(a?: number, b?: number): number {
    if (a === undefined) return Math.floor(this.next01() * 2147483647);
    if (b === undefined) return Math.floor(this.next01() * a);
    return a + Math.floor(this.next01() * (b - a));
  }
  NextDouble(): number { return this.next01(); }
}
/** Call of a server-bound method: POST /api/<Class>/<Method> with {state,args}; the reply is {result,state,messages}. Base URL: globalThis.CS_API_BASE. */
export async function csApi<T>(cls: string, method: string, args: unknown[], state?: unknown): Promise<T> {
  const base = (globalThis as { CS_API_BASE?: string }).CS_API_BASE ?? "";
  const res = await fetch(`${base}/api/${cls}/${method}`, { method: "POST", headers: { "Content-Type": "application/json" }, body: JSON.stringify({ state: state ?? {}, args }) });
  if (!res.ok) throw new Exception(`${cls}.${method} failed: HTTP ${res.status}`);
  const reply = (await res.json()) as { result: T };
  return reply.result;
}
