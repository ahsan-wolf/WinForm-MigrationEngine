using System;
using System.Collections.Generic;
using System.Linq;

// Feature sample: iterators, ref/out, tuples, patterns, nullable, local functions, params/optional arguments, generics, indexers, static constructors, using, exceptions.
namespace Samples
{
    public class Matrix
    {
        private readonly double[,] _cells;
        public static readonly Matrix Identity2;
        static Matrix() { Identity2 = new Matrix(2); Identity2[0, 0] = 1; Identity2[1, 1] = 1; }
        public Matrix(int n) { _cells = new double[n, n]; }
        public double this[int r, int c] { get { return _cells[r, c]; } set { _cells[r, c] = value; } }
    }

    public class Temp : IDisposable
    {
        public static List<string> Log = new List<string>();
        private readonly string _name;
        public Temp(string name) { _name = name; Log.Add("open " + name); }
        public void Dispose() { Log.Add("close " + _name); }
    }

    public static class Advanced
    {
        public static IEnumerable<int> Fib(int count)
        {
            int a = 0, b = 1;
            for (int i = 0; i < count; i++) { yield return a; int t = a + b; a = b; b = t; }
        }

        public static void Swap<T>(ref T x, ref T y) { T tmp = x; x = y; y = tmp; }

        public static bool Divide(int a, int b, out int result)
        {
            if (b == 0) { result = 0; return false; }
            result = a / b; return true;
        }

        public static (int Min, int Max) Range(params int[] values) => (values.Min(), values.Max());

        public static string Describe(object o)
        {
            switch (o)
            {
                case null: return "null";
                case int i when i > 100: return "big " + i;
                case int i: return "int " + i;
                case string s: return "str " + s.Length;
                case Matrix m: return "matrix";
                default: return "other";
            }
        }

        public static string Size(int n) => n switch { < 0 => "neg", 0 => "zero", < 10 => "small", _ => "large" };

        public static T MaxOf<T>(T a, T b) where T : IComparable<T> { return a.CompareTo(b) >= 0 ? a : b; }

        public static string Greet(string name, string greeting = "Hello", int times = 1)
        {
            var s = "";
            for (int i = 0; i < times; i++) s += greeting + " " + name + ";";
            return s;
        }

        public static int Sum(params int[] xs) { int t = 0; foreach (var x in xs) t += x; return t; }

        public static List<string> Run()
        {
            var log = new List<string>();
            log.Add(string.Join(",", Fib(8)));                              // 0,1,1,2,3,5,8,13
            int p = 1, q = 2; Swap(ref p, ref q);
            string s1 = "a", s2 = "b"; Swap(ref s1, ref s2);
            log.Add(p + "" + q + s1 + s2);                                  // 21ba
            int r;
            log.Add(Divide(7, 2, out r) + ":" + r + ":" + Divide(1, 0, out int z) + ":" + z);   // True:3:False:0
            var (lo, hi) = Range(4, 9, 2);
            var tuple = Range(5, 1);
            log.Add(lo + "-" + hi + "|" + tuple.Min + "-" + tuple.Max);     // 2-9|1-5
            log.Add(Describe(null) + "," + Describe(500) + "," + Describe(5) + "," + Describe("hey") + "," + Describe(Matrix.Identity2) + "," + Describe(2.5));   // null,big 500,int 5,str 3,matrix,other
            log.Add(Size(-3) + Size(0) + Size(4) + Size(40));              // negzerosmalllarge
            log.Add(MaxOf(3, 9) + MaxOf("pear", "apple"));                  // 9pear
            log.Add(Greet("Bob") + Greet("Al", times: 2) + Greet("Cy", "Hi"));   // Hello Bob;Hello Al;Hello Al;Hi Cy;
            log.Add(Sum() + "," + Sum(1) + "," + Sum(1, 2, 3) + "," + Sum(new[] { 4, 5 }));    // 0,1,6,9

            int? maybe = null;
            int? some = 5;
            log.Add((maybe ?? -1) + "," + (some ?? -1) + "," + maybe.HasValue + "," + (some + 1) + "," + some.Value);   // -1,5,False,6,5
            string text = null;
            log.Add((text?.Length ?? 0) + "," + (text ?? "dflt"));          // 0,dflt

            int Square(int x) => x * x;                                     // local function
            log.Add(Square(7) + "," + new[] { 1, 2, 3 }.Select(Square).Sum());   // 49,14

            var m = new Matrix(3); m[1, 1] = 4.5;
            log.Add(m[1, 1] + "," + Matrix.Identity2[1, 1]);                // 4.5,1

            using (var t1 = new Temp("one")) { log.Add("body"); }
            log.Add(string.Join("/", Temp.Log));                             // open one/close one

            try { var arr = new List<int> { 1, 2 }; int bad = arr[5]; }
            catch (ArgumentOutOfRangeException) { log.Add("index"); }
            catch (Exception ex) { log.Add("other " + ex.GetType().Name); }
            try { throw new ArgumentException("bad"); }
            catch (Exception ex) when (ex is ArgumentException) { log.Add("arg"); }
            return log;
        }
    }
}
