using System;
using System.IO;
using System.Linq;

if (args.Length != 1) return 2;
string root = Path.GetFullPath(args[0]);
void Expect(string folder, string expected) {
    string result = PinnedLoader.Check(Path.Combine(root, folder));
    if (result != expected) throw new InvalidOperationException($"{folder}: expected {expected}, got {result}");
    Console.WriteLine($"{folder}: {result}");
}
int Loaded() => AppDomain.CurrentDomain.GetAssemblies().Count(a =>
    a.GetName().Name?.StartsWith("AirspireSynthetic", StringComparison.Ordinal) == true);
Expect("Absent", "ABSENT: NO EXTERNAL IL EXECUTED");
Expect("Wrong", "REJECTED: SHA256");
Expect("TooLarge", "REJECTED: SIZE");
if (Loaded() != 0) throw new InvalidOperationException("Fixture loaded before validation");
const string success = "PINNED PAIR: 113 | DEP: 55 | CALLBACK: 1";
Expect("Right", success);
Expect("Wrong", "REJECTED: SHA256");
Expect("Right", success);
if (Loaded() != 2) throw new InvalidOperationException("Expected exactly one entry and one dependency");
return 0;
