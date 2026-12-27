namespace Daqifi.SignalLab.Analysis;

/// <summary>Values by their rank, without a full sort.</summary>
internal static class OrderStatistics
{
    /// <summary>The middle value (the higher of the two for an even count). Changes the order of <paramref name="values"/>.</summary>
    public static double Median(Span<double> values) => Select(values, values.Length / 2);

    /// <summary>The value that a sort would put at <paramref name="rank"/>. Changes the order of <paramref name="values"/>.</summary>
    public static double Select(Span<double> values, int rank)
    {
        // Hoare's selection. The middle value as the pivot keeps it fast for values that are in order.
        int low = 0, high = values.Length - 1;
        while (low < high)
        {
            var pivot = values[(low + high) / 2];
            int i = low, j = high;
            while (i <= j)
            {
                while (values[i] < pivot) { i++; }
                while (values[j] > pivot) { j--; }
                if (i > j) { break; }
                (values[i], values[j]) = (values[j], values[i]);
                i++;
                j--;
            }

            if (rank <= j) { high = j; }
            else if (rank >= i) { low = i; }
            else { break; }
        }

        return values[rank];
    }
}
