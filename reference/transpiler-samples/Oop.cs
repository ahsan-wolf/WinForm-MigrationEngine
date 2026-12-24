using System;
using System.Collections.Generic;
using System.Linq;

// Feature sample: classes, interfaces, inheritance, polymorphism, access modifiers, collections, delegates, events, generics.
namespace Samples
{
    public interface IShape
    {
        double Area();
        string Name { get; }
    }

    public abstract class Shape : IShape
    {
        protected string label;
        internal int Id;
        private static int _next = 1;

        protected Shape(string label) { this.label = label; Id = _next++; }
        public abstract double Area();
        public virtual string Name { get { return label; } }
        public override string ToString() { return Name + "#" + Id + "(" + Math.Round(Area(), 2) + ")"; }
    }

    public class Circle : Shape
    {
        private readonly double _r;
        public Circle(double r) : base("circle") { _r = r; }
        public override double Area() { return Math.PI * _r * _r; }
    }

    public class Rect : Shape
    {
        public double W { get; set; }
        public double H { get; set; }
        public Rect(double w, double h) : base("rect") { W = w; H = h; }
        public Rect(double side) : this(side, side) { }
        public override double Area() => W * H;
        public override string Name => "R:" + label;
    }

    public struct Point
    {
        public int X, Y;
        public Point(int x, int y) { X = x; Y = y; }
        public static Point operator +(Point a, Point b) { return new Point(a.X + b.X, a.Y + b.Y); }
    }

    public enum Level { Low = 1, Mid, High }

    public delegate int Op(int a, int b);

    public class Counter
    {
        public event EventHandler Changed;
        public event Action<int> Reached;
        private int _value;
        public int Value
        {
            get { return _value; }
            set { _value = value; if (Changed != null) Changed(this, EventArgs.Empty); if (_value >= 3) Reached?.Invoke(_value); }
        }
    }

    public class Node<T> { public T Item; public Node<T> Next; }

    public class Stack2<T>
    {
        private Node<T> _head;
        public int Count { get; private set; }
        public void Push(T item) { _head = new Node<T> { Item = item, Next = _head }; Count++; }
        public T Pop()
        {
            if (_head == null) throw new InvalidOperationException("empty");
            var item = _head.Item; _head = _head.Next; Count--; return item;
        }
    }

    public class NameList : List<string>
    {
        public string Longest() { return this.OrderByDescending(s => s.Length).First(); }
    }

    public static class Oop
    {
        public static List<string> Run()
        {
            var log = new List<string>();

            // polymorphism through the base type and the interface
            var shapes = new List<Shape> { new Circle(1), new Rect(2, 3), new Rect(2) };
            foreach (IShape s in shapes) log.Add(s.ToString());       // circle#1(3.14) R:rect#2(6) R:rect#3(4)
            log.Add(shapes.Sum(s => s.Area()).ToString("0.00"));       // 13.14
            log.Add((shapes[1] is Rect r ? "rect " + r.W : "other") + (shapes[0] is Rect ? "!" : "?"));   // rect 2?

            // struct value semantics, operator overload, enum
            var p1 = new Point(1, 2);
            var p2 = p1;
            p2.X = 10;
            var p3 = p1 + p2;
            log.Add(p1.X + "," + p2.X + "," + p3.X + "," + p3.Y);     // 1,10,11,4
            Level lv = Level.Mid;
            log.Add(lv + ":" + (int)lv + ":" + (Level)3);              // Mid:2:High

            // delegates, events, lambdas
            Op add = (a, b) => a + b;
            Op mul = delegate (int a, int b) { return a * b; };
            Func<int, int> twice = x => x * 2;
            log.Add(add(2, 3) + "," + mul(2, 3) + "," + twice(add(1, 1)));   // 5,6,4
            var counter = new Counter();
            var changes = 0;
            var reached = new List<int>();
            counter.Changed += (s, e) => changes++;
            counter.Reached += reached.Add;
            for (int i = 0; i < 4; i++) counter.Value = i;
            log.Add(changes + ":" + string.Join(",", reached));        // 4:3

            // collections: list, dictionary, set, queue, stack, linked list, typed collection, generics, LINQ
            var words = new List<string> { "pear", "fig", "banana", "kiwi" };
            words.Sort();
            words.Add("apple");
            words.Remove("fig");
            var dict = new Dictionary<string, int>();
            foreach (var w in words) dict[w] = w.Length;
            int found;
            log.Add(string.Join(",", words) + "|" + dict["banana"] + "|" + dict.ContainsKey("fig") + "|" + dict.TryGetValue("kiwi", out found) + found);   // banana,kiwi,pear,apple|6|False|True4
            var set = new HashSet<int> { 1, 2, 2, 3 };
            var q = new Queue<int>(); q.Enqueue(1); q.Enqueue(2);
            var st = new Stack<int>(); st.Push(1); st.Push(2);
            var ll = new LinkedList<string>(); ll.AddLast("b"); ll.AddFirst("a"); ll.AddLast("c");
            log.Add(set.Count + ":" + q.Dequeue() + ":" + st.Pop() + ":" + string.Join("", ll));        // 3:1:2:abc
            var mine = new Stack2<string>(); mine.Push("x"); mine.Push("y");
            log.Add(mine.Pop() + mine.Pop() + mine.Count);              // yx0
            var names = new NameList { "al", "bobby", "cy" };
            log.Add(names.Longest() + names.Count);                     // bobby3
            var even = Enumerable.Range(1, 10).Where(n => n % 2 == 0).Select(n => n * n).ToList();
            log.Add(string.Join(",", even) + ":" + even.Max() + ":" + words.Any(w => w.StartsWith("k")) + ":" + words.OrderBy(w => w.Length).ThenBy(w => w).First());   // 4,16,36,64,100:100:True:kiwi

            // exceptions
            try { mine.Pop(); }
            catch (InvalidOperationException ex) { log.Add("caught " + ex.Message); }   // caught empty
            finally { log.Add("done"); }
            return log;
        }
    }
}
