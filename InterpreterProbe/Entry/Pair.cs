using System;
using AirspireSyntheticDependency;

namespace AirspireSyntheticEntry {
    public static class Pair {
        public static int Run(int input, Func<int, Type, int> callback) {
            int intermediate = ProbeMath.Check(input);
            return callback(intermediate, typeof(ProbeMath));
        }
    }
}
