using System;

namespace DLS.Simulation
{
    // Subtractive generator used by seeded System.Random in the original Mono Player.
    // Keep the full state serializable, including the circular cursors.
    public sealed class SimulationRandom
    {
        public readonly int[] table = new int[56];
        public int i, j = 21;
        public long draws;

        public SimulationRandom(int seed)
        {
            int a = 161803398 - (seed == int.MinValue ? int.MaxValue : Math.Abs(seed));
            table[55] = a;
            int b = 1;
            for (int n=1;n<55;n++)
            {
                int k = n*21%55;
                table[k] = b;
                b = a-b;
                if (b<0) b += int.MaxValue;
                a = table[k];
            }
            for (int pass=0;pass<4;pass++)
                for (int n=1;n<=55;n++)
                {
                    table[n] -= table[1+(n+30)%55];
                    if (table[n]<0) table[n] += int.MaxValue;
                }
        }

        public int Next()
        {
            if (++i == 56) i = 1;
            if (++j == 56) j = 1;
            int value = table[i]-table[j];
            if (value == int.MaxValue) value--;
            if (value<0) value += int.MaxValue;
            draws++;
            return table[i] = value;
        }

        public int Next(int min, int max) => min + (int)(Next() * (1.0/int.MaxValue) * (max-min));
        public void NextBytes(Span<byte> bytes)
        {
            for (int n=0;n<bytes.Length;n++) bytes[n]=(byte)Next();
        }
    }
}
