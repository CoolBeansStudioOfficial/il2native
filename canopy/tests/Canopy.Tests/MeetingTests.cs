using Canopy.Cpu;

namespace CanopyTests;

/// <summary>Lists that are put in order and then met, against what sets say they have in common.</summary>
public class MeetingTests
{
    [Fact]
    public void Lists_are_put_in_order_and_met()
    {
        var workers = new Workers(4, 16);
        for (var seed = 0; seed < 40; seed++)
        {
            var random = new Random(seed);
            var (sides, keys, most) = (random.Next(2, 6), random.Next(1, 30), random.Next(1, 200));
            var lists = new (int[] Starts, int[] Members, int[] Values, int[] Key, int[] Order)[sides];
            for (var side = 0; side < sides; side++)
            {
                var rows = random.Next(0, 600);
                var key = Enumerable.Range(0, rows).Select(_ => random.Next(keys) - 1).ToArray();
                var order = Enumerable.Range(0, rows).Select(_ => random.Next(3) == 0 ? -1 - random.Next(most) : random.Next(most)).ToArray();

                // Several keys share a list, which has the word of its key with each row.
                const int Places = 5;
                var starts = new int[Places + 1];
                var members = new List<int>();
                for (var place = 0; place < Places; place++)
                {
                    starts[place] = members.Count / 2;
                    for (var row = 0; row < rows; row++)
                        if ((key[row] + 1) % Places == place) members.AddRange([key[row], row]);
                }

                starts[Places] = rows;
                var (held, values) = (members.ToArray(), new int[rows]);
                Arranging.Arrange(starts, Places, held, 2, 1, order, values, workers);
                lists[side] = (starts, held, values, key, order);
            }

            var index = new KeyIndex(0, 0, 0, 5, 1);
            var meeting = new Meeting(sides);
            for (var wanted = -1; wanted < keys; wanted++)
            {
                for (var side = 0; side < sides; side++)
                {
                    var (starts, members, values, _, _) = lists[side];
                    var place = (wanted + 1) % 5;
                    var (from, to) = (starts[place], starts[place + 1]);
                    meeting.Side(side, values, index.First(members, from, to, wanted), index.After(members, from, to, wanted));
                }

                var found = new List<uint>();
                while (meeting.Next())
                {
                    var value = (uint)lists[0].Values[meeting.From(0)];
                    found.Add(value);
                    for (var side = 0; side < sides; side++)
                    {
                        var (_, members, _, key, order) = lists[side];
                        var rows = Enumerable.Range(meeting.From(side), meeting.To(side) - meeting.From(side)).Select(t => members[2 * t + 1]).Order().ToList();
                        Assert.Equal(Enumerable.Range(0, key.Length).Where(row => key[row] == wanted && (uint)order[row] == value), rows);
                    }
                }

                var common = Enumerable.Range(0, sides)
                    .Select(side => Enumerable.Range(0, lists[side].Key.Length).Where(row => lists[side].Key[row] == wanted).Select(row => (uint)lists[side].Order[row]))
                    .Aggregate((one, other) => one.Intersect(other));
                Assert.Equal(common.Order(), found);
            }
        }
    }
}
