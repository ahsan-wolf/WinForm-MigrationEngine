using System;
using System.Collections.Generic;
using System.Text;

// Feature sample: variables, data types, control flow, string and Math library.
// Expected output of Run() is in the comments (checked by running the emitted JavaScript).
namespace Samples
{
    public static class Basics
    {
        public static int GlobalCounter = 10;               // static ("global") variable
        private const double Rate = 0.25;
        private static readonly string Prefix = "n=";

        public static List<string> Run()
        {
            var log = new List<string>();

            // 1) local / static variables, 2) data types
            int a = 7, b = 2;
            float f = 1.5f;
            double d = 10.0 / 4;
            decimal money = 19.99m;
            char c = 'A';
            bool flag = a > b && !(d < 1);
            long big = 123456789L;
            log.Add(a / b + "," + a % b + "," + d + "," + money + "," + (char)(c + 1) + "," + flag + "," + big);   // 3,1,2.5,19.99,B,True,123456789
            GlobalCounter += 5;
            log.Add(Prefix + GlobalCounter);                 // n=15

            int[] numbers = { 5, 3, 9, 1 };
            Array.Sort(numbers);
            int[,] grid = new int[2, 3];
            grid[1, 2] = 42;
            int[][] jagged = new int[2][];
            jagged[0] = new int[] { 1, 2 };
            log.Add(string.Join(" ", numbers) + "|" + numbers.Length + "|" + grid[1, 2] + "|" + jagged[0][1]);       // 1 3 5 9|4|42|2

            // 5) if / else if / else, switch
            log.Add(Grade(95) + Grade(75) + Grade(10));      // ABF
            log.Add(Day(3) + Day(6) + Day(9));               // MidWeekendOther

            // 6) for / while / do-while / foreach
            int sum = 0;
            for (int i = 1; i <= 5; i++) { if (i == 3) continue; sum += i; }
            int n = 0;
            while (n < 3) n++;
            do { n += 10; } while (n < 5);
            var sb = new StringBuilder();
            foreach (var x in numbers) sb.Append(x).Append(';');
            log.Add(sum + "," + n + "," + sb);               // 12,13,1;3;5;9;

            // 9) string and Math library
            string s = "  Hello, World  ";
            string t = s.Trim().ToUpper();
            log.Add(t + "|" + t.Substring(0, 5) + "|" + t.IndexOf("WORLD") + "|" + t.Replace("L", "_") + "|" + t.Contains("LO,") + "|" + "7".PadLeft(3, '0'));   // HELLO, WORLD|HELLO|7|HE__O, WOR_D|True|007
            string[] parts = "a,b,,c".Split(',');
            log.Add(parts.Length + ":" + string.Join("-", parts) + ":" + string.IsNullOrEmpty(parts[2]));               // 4:a-b--c:True
            log.Add(Math.Max(3, 8) + "," + Math.Abs(-2.5) + "," + Math.Pow(2, 10) + "," + Math.Sqrt(81) + "," + Math.Floor(2.7) + "," + Math.Ceiling(2.1) + "," + Math.Round(2.5) + "," + Math.Round(3.5) + "," + Math.Round(1.2345, 2));   // 8,2.5,1024,9,2,3,2,4,1.23
            log.Add(string.Format("{0}-{1:0.00}-{2}", 1, 3.14159, "x") + "|" + $"{a}+{b}={a + b}");                    // 1-3.14-x|7+2=9
            int parsed;
            bool ok = int.TryParse("123", out parsed);
            log.Add(ok + ":" + (parsed + 1) + ":" + Convert.ToInt32("40") + ":" + (int)3.99 + ":" + (int)(Rate * 100));  // True:124:40:3:25
            return log;
        }

        public static string Grade(int score)
        {
            if (score >= 90) return "A";
            else if (score >= 70) return "B";
            else return "F";
        }

        public static string Day(int d)
        {
            switch (d)
            {
                case 1:
                case 2:
                    return "Early";
                case 3:
                    return "Mid";
                case 6:
                case 7:
                    return "Weekend";
                default:
                    return "Other";
            }
        }
    }
}
