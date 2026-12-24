namespace Canopy.Compiler.Rules;

/// <summary>
/// What a line of a kernel does, or a piece of a line where there can be any number of operands. A and B are the numbers that an
/// <see cref="Instruction"/> has besides its operands.
/// </summary>
public enum Act
{
    /// <summary>An empty line.</summary>
    Blank,

    // Statements.

    /// <summary>Begins a loop that something inside ends.</summary>
    Forever,

    /// <summary>Leaves the loop unless the first holds.</summary>
    BreakUnless,

    /// <summary>Goes on with the next row unless the first holds. A is 1 if that is the next turn of a loop.</summary>
    SkipUnless,

    /// <summary>Puts the third at the place that is the second in the array that is the first.</summary>
    SetArray,

    /// <summary>Gives the first what the second is.</summary>
    Set,

    If, Else, Begin, End, IfBegin, ElseBegin,

    /// <summary>Begins what is done unless the first holds.</summary>
    UnlessBegin,

    /// <summary>A loop that the first goes through from the second to before the third.</summary>
    OverRows,

    /// <summary>A loop that is run as often as the second says.</summary>
    OverCount,

    Break, Continue,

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

    /// <summary>A is the column of starts that rows are found by, and B that of the members.</summary>
    RowOf,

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

    /// <summary>Whether the row at the first operand has a key. A is the column of starts, and B that of the members.</summary>
    HasKey,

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

    // Those that are kept of several rows, which are put next to each other.

    /// <summary>Says that all are kept so far.</summary>
    VectorAll,

    /// <summary>Leaves out the rows for which the operand does not hold.</summary>
    VectorKeep,

    /// <summary>Begins to make room for as many rows as a vector has.</summary>
    VectorGrow,

    /// <summary>Puts the values of those that are kept next to each other. B is the column of the result.</summary>
    VectorPut,

    /// <summary>Counts those that are kept.</summary>
    VectorMade,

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

    // Graphics cards. The frames of their kernels are texts with holes. Each text between two holes is a piece, and so is what fills one.

    /// <summary>An operand as it is, or the word that stands for it.</summary>
    Put, PutWord,

    /// <summary>A as a number.</summary>
    PutNumber,

    /// <summary>The type of Kind.</summary>
    PutType,

    /// <summary>Where the column that is A begins, how large it is, and how many rows the count that is A says.</summary>
    PutPlace, PutSize, PutRows,

    /// <summary>Names the hash that follows.</summary>
    HashedKey, EndOfLine,

    /// <summary>A column's place and size as names of their own.</summary>
    NamePlace, NameSize,

    // Values that only graphics cards need.

    /// <summary>A result of a function that gives several. A is its number.</summary>
    ReturnField,

    /// <summary>Keeps a column of what a row makes in a register. A is its number, and B is 1 if it has 64 bits.</summary>
    KeepMade,

    // What a part of a rule ends with, in the kernels for repeats that do everything together.

    /// <summary>Which rows, next to each other, the next part is for: the first of them, and how many.</summary>
    Go,

    /// <summary>The same for rows of which each leads to the next one.</summary>
    Follow,

    /// <summary>A is the number of the rule that what is made counts for.</summary>
    CountFor,

    /// <summary>What is kept becomes a row of the fact that is A.</summary>
    Insert,

    /// <summary>Says so if what is kept as A is more than B.</summary>
    TooDeep,

    /// <summary>The low bits of a number with 64 bits.</summary>
    Narrow,

    /// <summary>A variable that begins as its operand.</summary>
    Vary,

    // Folds. A is the number of a total, or -1 for the state. B is the number of a state, or -1 for the one that a loop is at.

    /// <summary>A field of the map that is the operand.</summary>
    MapFieldOf,

    /// <summary>What has several fields declares each. Those with few states have one for each state, and otherwise B is how many there are.</summary>
    DeclareField, DeclareArray, DeclareTotal,

    /// <summary>One of a map's fields by a state that is only known when it runs: opened once for each state but the first.</summary>
    PickOpen, PickNext, PickPlace,

    /// <summary>Two totals together, one on each side.</summary>
    SumOpen, SumBetween, SumClose,

    /// <summary>A total at the place that is the operand. B is how many words are before it.</summary>
    LoadTotal,

    /// <summary>Stores the value that is the second operand.</summary>
    StoreTotal,

    // What is found out before there are lines, and never written.

    /// <summary>A constant. A is a small one, as <see cref="Lower"/> has it, unless the quantity says which.</summary>
    Literal,

    /// <summary>Something that has a name already.</summary>
    Named,

    /// <summary>The number of the row, and its place among those that wait.</summary>
    Row, Member,

    /// <summary>What an effect gives.</summary>
    Result,

    /// <summary>A part of what a call gives. A is its number, and B is 1 for the bytes of a number.</summary>
    Item,

    /// <summary>The beginning of what is done for something, in the block that is there.</summary>
    Enter,

    /// <summary>What a body gives to whoever wrote it. A is its number.</summary>
    Give,
}

/// <summary>One line of a kernel, or a piece of one. All of them are in their order.</summary>
/// <param name="Kind">What kind of value it computes or stores.</param>
/// <param name="From">What kind its first operand is, or how its column is stored.</param>
/// <param name="Depth">How many blocks it is in.</param>
/// <param name="Result">What the value that it computes is called.</param>
[Table] public readonly partial record struct Instruction(
    Act Do, Plan.Primitive Kind, Plan.Primitive From, int Depth, Range<byte> Result, Range<Operand> Operands, int A, int B);

/// <param name="Text">What it is called, or what it is if it is a number.</param>
[Table] public readonly partial record struct Operand(Range<byte> Text, Plan.Primitive Kind);
