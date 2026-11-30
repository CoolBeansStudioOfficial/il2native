#nullable enable
using System;
static class Program
{
    static void Main()
    {
        int[] nums = new int[] { 1, 2, 3 };
        int? f = nums.Length > 0 ? nums[0] : null;
        Console.WriteLine(f!.Value);
    }
}
