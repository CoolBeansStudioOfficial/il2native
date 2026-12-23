namespace Canopy.Compiler.Rules;

/// <summary>
/// What a line of a kernel does, or a piece of a line where there can be any number of operands. A and B are the numbers that an
/// <see cref="Instruction"/> has besides its operands.
/// </summary>
public enum Act
{
    /// <summary>An empty line.</summary>
    Blank,

    /// <summary>A line that is text already.</summary>
    Text,

    // Statements.

    /// <summary>Begins a loop that something inside ends.</summary>
    Forever,

    /// <summary>Leaves the loop unless the first holds.</summary>
    BreakUnless,

    /// <summary>Goes on with the next row unless the first holds. The second is the statement that does.</summary>
    SkipUnless,

    /// <summary>Puts the third at the place that is the second in the array that is the first.</summary>
    SetArray,

    /// <summary>Gives the first what the second is.</summary>
    Set,

    If, Else, Begin, End, IfBegin, ElseBegin,

    /// <summary>A step of a search by halves: if the first holds, the second becomes the third, and otherwise the fourth the fifth.</summary>
    Halve,

    /// <summary>A loop that the first goes through from the second to before the third.</summary>
    OverRows,

    /// <summary>A loop that the first goes through from the second on, each time to what the third says, as long as that is a row.</summary>
    OverNext,

    /// <summary>A loop that is run as often as the second says.</summary>
    OverCount,

    While, Break, Continue,

    // Values. Each gets a name.

    /// <summary>What another one is.</summary>
    Copy,

    /// <summary>A variable that gets its value later.</summary>
    Declare,

    /// <summary>A is a column, and B is 1 if the row may be missing and 2 in a function. From says how it is stored.</summary>
    Load,

    /// <summary>A is the row count.</summary>
    RowCount,

    Choose,

    /// <summary>A is the operation.</summary>
    Unary, Binary,

    Convert,

    /// <summary>One of the words that order a value. A is 1 for the first of two, 2 for the second, and 0 for the only one.</summary>
    Word,

    /// <summary>A is the column.</summary>
    HasBit, Await, TakeOne,

    IsSampled, LoadArray,

    /// <summary>The bytes of a number. A is 1 if it has a sign.</summary>
    Leb,

    // Values with any number of operands, each of which is a piece of its own. Some are taken as words.

    /// <summary>A is the growing table.</summary>
    Has,

    /// <summary>A is the function.</summary>
    Call,

    /// <summary>A is the column of starts.</summary>
    Place,

    /// <summary>A is the function, and B the result that it writes to.</summary>
    WriteCall,

    ReturnAll, FirstOperand, NextOperand, FirstWord, NextWord, EndOfCall,

    /// <summary>A hash: a piece for each word, one for where it begins, and another for each word.</summary>
    Bucket, Hash, NoHash, Hashed, EndOfBucket,

    /// <summary>A loop over the rows with a hash. A is the column of their first ones, and B that of the next ones.</summary>
    OverChain, EndOfChain,

    /// <summary>A loop over the members of a set from the first operand on. A is the column of the next ones, and B is 1 if the set may be unknown.</summary>
    OverSet,

    // What rows store. A is the column, and B is 1 if it has 64 bits.

    Store, SetOne, Mark, ClaimOne, Claim, ClaimColumn, EndOfClaim, ElseClaimed, Differs, NextDiffers, EndOfDiffers, Lower, Raise,

    /// <summary>A is the column of bits, and B the number of the fact.</summary>
    Reach, SpreadLower, SpreadRaise,

    AddTo, CountRow,

    /// <summary>A is the number of the result, or -1 if there is only one. B is that of its column.</summary>
    Grow, GrowColumn, EndOfGrow, StoreMade, CountMade,

    /// <summary>A is the number of the result.</summary>
    WriteText, WriteFixed, WriteSigned, WriteUnsigned, WriteRange,

    Return, StopRow,

    // Values of several rows at once.

    VectorRows, VectorCopy, VectorLoad, VectorStore, VectorRowCount, VectorChoose, VectorUnary, VectorBinary, VectorConvert, VectorWord,

    // Whole kernels and functions.

    /// <summary>A is its number.</summary>
    Kernel, EndOfKernel,

    /// <summary>A is its number, and B is 1 if it writes bytes and gives nothing.</summary>
    Function,

    /// <summary>The same for one that gives several values, whose kinds follow.</summary>
    FunctionOfSeveral, FirstKind, NextKind, EndOfKinds, Parameter, EndOfParameters,

    /// <summary>A is the column.</summary>
    NameColumn, NameIndex, NewSums,

    /// <summary>A is how many numbers it has.</summary>
    NewArray,

    FinishSums,

    // What goes over rows.

    FromFirst, OverVectors, OverRest, OverAll, NextLabel, NameBefore, NameNumber,

    /// <summary>A is the count of the part's rows.</summary>
    EndOfPart, OverPart, NextPart,

    /// <summary>A is the column of the numbers, and B the part.</summary>
    AddNumber,

    /// <summary>A is the fact's column, and B the count of its rows.</summary>
    NameRows,

    TakeFact,

    /// <summary>A is the fact.</summary>
    OfFact,

    OwnRow,

    /// <summary>A is the column of starts.</summary>
    OverMembers,

    /// <summary>A is the column of members, or -1 if the row itself is meant.</summary>
    NameMember, ReachMember,

    // What kernels are given and give back. A is the number of the result, and B that of its column.

    NameOnly, NoneMade, GiveMade, NameWritten, NameResult, NameMade, GiveResult, IfFirst,

    /// <summary>A is the number of what is carried.</summary>
    TakeCarried, GiveCarried,

    // Trees. A is the column of the parents.

    ClimbInOrder,

    /// <summary>A is the number of the state, and B the column of what is known after each row. The operand is what a row without a parent has.</summary>
    StateOfParent, StateAbove, StateOfChild,

    /// <summary>B is the column that says who is done.</summary>
    ClimbUp, AlongPath, EndOfClimb,

    /// <summary>A is the column of starts, and B that of the members.</summary>
    AscendFrom, OverChildren,

    /// <summary>A is the number of the state.</summary>
    BeginState, KeepState,

    /// <summary>B is the column of how many children wait.</summary>
    EndOfAscend,

    NameCombined, RiseInOrder, GiveToParent,

    /// <summary>A is the column of the states, and B what those without children begin with.</summary>
    RiseUp,

    EndOfRise,
}
