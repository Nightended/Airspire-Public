using System;
using System.IO;

InputTests.Run();
PreloadCacheTests.Run();
int[] schedule = ModelOrder.Schedule();
if (schedule.Length != 1868 || new System.Collections.Generic.HashSet<int>(schedule).Count != 1868 ||
    Array.IndexOf(schedule,805) >= Array.IndexOf(schedule,26) ||
    Array.IndexOf(schedule,1131) >= Array.IndexOf(schedule,1038))
    throw new InvalidDataException("Mono model initialization order");
CodeProbe.CheckGuard();
CodeProbe.CheckSceneGuard();
var pair = File.ReadAllBytes(Path.Combine(args[0], "Generated", "Right", PinnedLoader.FileName));
var sdk = Path.Combine(args[0], "AirspireBindings.bin");
void Check(int input, int expected, bool reject)
{
    int count = 0;
    string message = PinnedLoader.CheckBindings(pair, input, sdk, x => {
        count++;
        return reject ? -1 : x;
    }, Console.WriteLine, out int value);
    if (count != 1 || value != expected || (reject && !message.Contains("FAIL SCENE")))
        throw new Exception(message);
    if (!reject && !message.Contains("TEXT OK   TYPE OK")) throw new Exception(message);
    Console.WriteLine(reject ? "Expected negative control passed" : message);
}
Check(8, 32, false);
Check(9, 96, false);
Check(9, 0, true);
Check(8, 32, false);
pair[^1] ^= 1;
if (PinnedLoader.CheckBindings(pair, 8, sdk, x => x, _ => {}, out int last) != "REJECTED: SHA256" || last != 0)
    throw new Exception("tampered pair accepted");
