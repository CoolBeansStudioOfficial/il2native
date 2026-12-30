using Canopy.Compiler.Plan;

namespace Canopy.Compiler.Division;

/// <summary>
/// The places for the pieces that rows write, as rules have put them there. A list is the pieces of an output or of a description,
/// and a call of a description is one piece of the list that it is in. The places of a call are found once for the description and
/// its arguments, and every list that has it has those same places.
/// </summary>
/// <param name="listed">Each list's pieces, with the choice that each is a part of and which of its lists, in the order of their numbers.</param>
/// <param name="listOf">The list of a description.</param>
/// <param name="at">The first place of a piece, by its list and its number.</param>
/// <param name="width">How many places it takes.</param>
sealed class PieceSlots(
    Layouts layouts, IReadOnlyDictionary<int, List<(Piece Piece, int Choice, int Branch)>> listed, Func<string, int> listOf, Func<int, int, int> at,
    Func<int, int, int> width)
{
    readonly Dictionary<int, ILookup<(int Choice, int Branch), int>> inside = [];
    readonly Dictionary<CallPiece, Divider.Slot?[]> calls = [];

    /// <summary>The places of an output's list, which has at least one.</summary>
    public IReadOnlyList<Divider.Slot> Of(int list)
    {
        var all = Places(list, -1, 0, null, new Dictionary<int, Expr>());
        return all.Length > 0 ? [.. all!] : [new(null)];
    }

    /// <summary>The places of one of the lists of a choice, or of a whole list.</summary>
    /// <param name="count">How many there are, or null for as many as its pieces need.</param>
    /// <param name="with">What the parameters of the description stand for.</param>
    Divider.Slot?[] Places(int list, int choice, int branch, int? count, IReadOnlyDictionary<int, Expr> with)
    {
        if (!inside.TryGetValue(list, out var numbers))
            inside.Add(list, numbers = listed[list].Index().ToLookup(p => (p.Item.Choice, p.Item.Branch), p => p.Index));
        var places = new Divider.Slot?[count ?? numbers[(choice, branch)].Select(n => at(list, n) + width(list, n)).DefaultIfEmpty(0).Max()];
        foreach (var number in numbers[(choice, branch)])
        {
            var (piece, first) = (listed[list][number].Piece, at(list, number));
            switch (piece)
            {
                case CallPiece call:
                    Called((CallPiece)Nodes.Replace<Piece>(call, with)).CopyTo(places, first);
                    break;
                case ChoosePiece choose:
                    var (holds, otherwise) = (Places(list, number, 0, width(list, number), with), Places(list, number, 1, width(list, number), with));
                    var condition = Nodes.Replace(choose.Condition, with);
                    for (var i = 0; i < width(list, number); i++) places[first + i] = new(null, condition, holds[i], otherwise[i]);
                    break;
                default:
                    // Short pieces next to each other share a place, in the order of the list.
                    var slot = new Divider.Slot(Nodes.Replace(piece, with));
                    places[first] = places[first] is { } before ? new(null, Parts: [.. before.Parts ?? [before], slot]) : slot;
                    break;
            }
        }

        return places;
    }

    Divider.Slot?[] Called(CallPiece call)
    {
        if (calls.TryGetValue(call, out var known)) return known;
        var called = layouts.Description(call.Description);
        var with = called.Parameters.Select((p, i) => (p.Id, Value: call.Arguments[i])).ToDictionary(p => p.Id, p => p.Value);
        return calls[call] = Places(listOf(call.Description), -1, 0, null, with);
    }
}
