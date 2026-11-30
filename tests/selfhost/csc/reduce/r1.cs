#nullable enable
using System;
static class Program
{
    static void Main()
    {
        int[] nums = [1, 2, 3];
        var firstOrNull = nums.Length > 0 ? (int?)nums[0] : null;
        Console.WriteLine(firstOrNull!.Value);
    }
}
