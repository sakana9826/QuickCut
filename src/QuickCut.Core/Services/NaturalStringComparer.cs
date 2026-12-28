using System.Text;

namespace QuickCut.Core.Services;

/// <summary>自然排序：数字段按数值比较，其余按不区分大小写的序号比较。</summary>
public sealed class NaturalStringComparer : IComparer<string>
{
    public static readonly NaturalStringComparer Instance = new();

    public int Compare(string? x, string? y)
    {
        if (ReferenceEquals(x, y)) return 0;
        if (x is null) return -1;
        if (y is null) return 1;

        int i = 0, j = 0;
        while (i < x.Length && j < y.Length)
        {
            if (char.IsDigit(x[i]) && char.IsDigit(y[j]))
            {
                int zi = i, zj = j;
                while (i < x.Length && x[i] == '0') i++;
                while (j < y.Length && y[j] == '0') j++;
                int si = i, sj = j;
                while (i < x.Length && char.IsDigit(x[i])) i++;
                while (j < y.Length && char.IsDigit(y[j])) j++;
                int lenX = i - si;
                int lenY = j - sj;
                if (lenX != lenY) return lenX < lenY ? -1 : 1;
                for (int k = 0; k < lenX; k++)
                {
                    if (x[si + k] != y[sj + k]) return x[si + k] < y[sj + k] ? -1 : 1;
                }
                int zerosX = si - zi;
                int zerosY = sj - zj;
                if (zerosX != zerosY) return zerosX < zerosY ? -1 : 1;
            }
            else
            {
                char cx = char.ToUpperInvariant(x[i]);
                char cy = char.ToUpperInvariant(y[j]);
                if (cx != cy) return cx < cy ? -1 : 1;
                i++;
                j++;
            }
        }
        if (i < x.Length) return 1;
        if (j < y.Length) return -1;
        return 0;
    }

    public static int ComparePaths(string a, string b)
    {
        int c = Instance.Compare(a, b);
        return c != 0 ? c : string.CompareOrdinal(a, b);
    }
}
