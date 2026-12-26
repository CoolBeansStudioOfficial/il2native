# Canopy specification

Canopy is a rule language in C# and the solver for it. A program written in Canopy is a set of rules over tables. The
rules are equations and the facts are their unknowns. Canopy solves the whole set when it is built, into one **general
form** that a GPU or a CPU runs as one operation.

IL2Native is written in Canopy. Sections 0 (how to read), 16 (testing) and 17 (development) of IL2Native's
specification apply here too. If the two documents conflict, IL2Native's wins and the conflict is reported.

---

## 1. Scope

- **Canopy exists for IL2Native.** A feature is added when a rule needs it, and not before.
- **Canopy knows nothing about compilers, IL or IL2Native.** It has its own project and tests, and references
  nothing in IL2Native.
- **A Canopy program is a pure function.** Bytes and tables go in, bytes and tables come out. The same input gives
  the same output on every device, in every run, however the work was divided.

Out of scope: reading files, networks or clocks from a rule; keeping state between runs; using several GPUs for one
run; and any way to write device code in a rule.

---

## 2. The language

Rules are ordinary C#, checked by the C# compiler and understood by its editors.

### 2.1 Tables

A table is a record type. Each property is a column.

```csharp
[Table] public readonly partial record struct Method(Identity Identity, Range<Op> Body);
[Table] public readonly partial record struct Call(Ref<Method> Caller, Ref<Method> Target);
```

- **Column types:** `bool`, integers of 8 to 64 bits, `float`, `double`, enums, small structs of these, and the
  three below.
- **`Ref<T>`** refers to a row of another table. Only Canopy creates one, so it always refers to a real row. An
  optional reference is `Ref<T>?`.
- **`Range<T>`** refers to consecutive rows, such as a method's operations. Text is a `Range<byte>`.
- **`range.IndexOf(row)`** is the position of a row in a range, or none if it is not in it. **`range.Part(from, count)`** is
  the rows from a position on, at most so many. Positions that the range does not have are left out.
- There are no objects, strings, arrays or pointers.
- Nothing in a table's declaration says how it is stored.

```csharp
// The next two operations after each one, and how far away they are.
[Rule]
static Facts<Soon> NextTwo(Table<Method> methods) =>
    from method in methods.Rows
    from op in method.Body.Rows
    let place = method.Body.IndexOf(op) ?? 0
    from later in method.Body.Part(place + 1, 2).Rows
    select new Soon(op, later, (method.Body.IndexOf(later) ?? 0) - place);
```

### 2.2 Facts and rules

A **rule** is a static method that reads tables and returns **facts**. A fact is a row of a table that rules
produce.

```csharp
[Fact(Combine.Any)] public readonly partial record struct Live(Ref<Method> Method);

// A call in a live method makes its target live.
[Rule]
static Facts<Live> CallsReach(Table<Call> calls) =>
    from call in calls
    where call.Caller.Live
    select new Live(call.Target);
```

- **Rules have no side effects.** They never change a table. Several rules may produce the same kind of fact, and
  their results are combined.
- **Following a reference is a dot.** `call.Caller.Live` asks whether the fact `Live` holds for that method. Canopy
  generates such a property for every fact identified by a single reference. If the fact carries a value, the
  property gives it.
- **Queries** use C#'s own syntax: `from`, `where`, `let`, `join`, `group`, `orderby`, `select`, and a second `from`
  to expand a range.

### 2.3 Combining facts

A fact has a **key**, which says what it is about, and may have a **value**. When rules produce one key more than
once, the fact's declaration says what happens:

| `Combine` | Result |
|---|---|
| `Any`, `All` | True if any, or all, are true |
| `Min`, `Max` | The smallest or largest |
| `Union` | All members of a set. A stated size limit turns it into "unknown", which contains everything |
| `Sum` | The total. Not allowed inside a repeat |
| `Only` | There must be one distinct value. Two different values are a defect in the rules, and are reported |

The order in which facts arrive can never matter, because no other way of combining exists.

### 2.4 Row functions

Logic too long for a query goes in ordinary static methods that the query calls.

```csharp
static Width WidthOf(TypeKind kind) => kind switch
{
    TypeKind.Int64 or TypeKind.Double => Width.Eight,
    TypeKind.Pointer                  => Width.Pointer,
    _                                 => Width.Four,
};
```

They may use locals, `if`, `switch`, arithmetic, other row functions, and loops with a constant limit. They may not
allocate, throw, recurse, use delegates or touch anything outside their arguments.

Arithmetic gives exactly the results .NET gives. Integer division is allowed only where the divisor cannot be zero,
or through a form that states the result for zero. A row function therefore always has a result, which lets Canopy
run it before knowing whether it is needed.

### 2.5 Trees

Tree commands replace chains, where each step needs the one before. The author gives a small set of states and what
one step does to one state. **Canopy works out the rest:** it applies every step to every state, combines the
results, and selects the real ones.

```csharp
// Is each operation inside a protected region? The state carries from one operation to the next.
[Rule]
static Facts<Protected> InsideTry(Table<Op> ops) =>
    from step in ops.SolveSequence(Inside.No, (Op op, Inside state) => op.Kind switch
    {
        OpKind.EnterTry => Inside.Yes,
        OpKind.LeaveTry => Inside.No,
        _               => state,
    })
    where step.Before == Inside.Yes
    select new Protected(step.Row);
```

| Command | Shape |
|---|---|
| `SolveSequence` | A row and the rows before it, within its range |
| `SolveUp` | A parent from its children |
| `SolveDown` | A child from its parent |
| `Follow` | Repeatedly following one reference per row to its end. For chains whose state is not small, such as finding where each instruction starts |

- The state is an enum or a small struct of them. Its number of values multiplies the work, and Canopy reports it.
- Combining steps is always valid, because it is the composition of functions over a finite set. The author has
  nothing to prove.
- `SolveUp` and `SolveDown` take a reference to the parent. If the references form a loop, that is a defect and is
  reported.

References that form loops, such as methods that call each other, are a graph and not a tree. **`Collapse`** takes each
row as a link and puts everything that leads to each other in one group.

```csharp
// Methods that call each other, directly or through others, are in one group.
[Rule]
static Facts<CallGroup> CallEachOther(Table<Call> calls) =>
    from member in calls.Collapse(call => call.Caller, call => call.Target)
    select new CallGroup(member.Row, member.Group);
```

- Every row of the linked table is in exactly one group, alone if need be. A group is named by its first row.
- The links between groups never form a loop, so what remains can be solved in order.
- A link with a missing end is left out.

### 2.6 Repeats

A **repeat** is a set of rules applied until they produce nothing new.

```csharp
[Repeat(BoundedBy = "call depth")]
static class Reachability
{
    [Rule] static Facts<Live> RootsAreLive(Table<Root> roots) =>
        from root in roots select new Live(root.Method);

    [Rule] static Facts<Live> CallsReach(Table<Call> calls) =>
        from call in calls where call.Caller.Live select new Live(call.Target);
}
```

- **Facts only grow.** Inside a repeat, a fact may be added, or its value may move one way in its declared order. It
  is never withdrawn.
- **Absence can be tested only when it is final.** A rule may ask whether a fact is *missing*, or read a total, only
  if that fact was finished before the repeat began.
- Together these guarantee one answer, whatever the order or number of rounds. Canopy checks both when it builds the
  rules.
- Each round considers only what the last one added.
- A repeat may create rows with new keys. The rules must bound how many, by combining to "unknown" or by a limit on
  nesting.

**Nested rows** refer to rows of their own table, as a type's argument is such a type too. A fact that states a `Nesting`
may be referred to while its repeat still makes it.

```csharp
[Fact(Combine.Any, Nesting = 8)]
public readonly partial record struct Constructed(Ref<Definition> Definition, Ref<Constructed>? Argument);

// Code that is compiled for one type makes another from it, such as a list of it.
[Rule]
static Facts<Constructed> FromArguments(Table<Constructed> types, Table<Makes> makes) =>
    from type in types.Rows
    join made in makes on type.Definition equals made.In
    where type.Nesting < 8
    select new Constructed(made.Of, type);
```

- `row.Nesting` is 0 for a row that refers to no other nested row, and otherwise one more than the deepest it refers to.
- Making a row that is nested deeper than stated is a defect. A rule prevents it by testing `Nesting`, as above.
- One repeat makes all rows of such a fact, because rows refer to them.
- A fact combined by `Union` or `Sum` cannot be nested.

### 2.7 Order, numbering and output

- **`orderby`** must give a complete order. If two rows could tie, the build fails until the rule says how to
  separate them.
- **`Number`** and **`RunningTotal`** give each row its position, or the total of the rows before it.
- **`WriteBytes`** produces output. One description gives both the size and the content of what a row writes, so
  they cannot disagree. Canopy computes all sizes, then all positions, then writes every row at once.
- **`Write`** is that description. It is a value: row functions may build, choose between and return one, and `+` puts one
  after another. Its `Size` is how many bytes it writes, for formats that put a length before the content.

```csharp
[Rule]
static Bytes Names(Table<Symbol> symbols) =>
    (from symbol in symbols.Rows orderby symbol select symbol).WriteBytes(symbol => Entry(symbol));

static Write Entry(Ref<Symbol> symbol)
{
    var content = Write.Byte(symbol.IsExported ? (byte)1 : (byte)0) + Write.Bytes(symbol.Name);
    return Write.Unsigned((ulong)content.Size) + content;
}
```

### 2.8 Pipelines

A **pipeline** names its inputs, its outputs, and the rules in between, grouped into stages. A stage may read only
its own inputs. Diagnostics are facts like any other. A pipeline is the unit Canopy compiles and runs.

### 2.9 What the build rejects

Canopy checks rules when they are built and reports errors in the editor at the offending code: a side effect; an
unsupported type or operation; a possible tie; an unguarded division; a loop or recursion without a constant limit;
a repeat that could withdraw a fact or test an unfinished one; a tree with too many states; a stage reading what it
was not given.

---

## 3. From rules to the general form

```text
rules (C#) → plan → general form ─┬→ WebGPU
                                  ├→ CUDA
                                  └→ CPU
```

**Canopy solves rules; it does not translate them.** All rules of a pipeline, across all its stages, form one system of
equations over its facts. The rules are known when the pipeline is built and only the data changes from run to run, so
the system is solved then. What is left of the rules at run time is their solution.

### 3.1 The plan

The **plan** is the whole pipeline in the five general forms: lookup, join, tree, rounds and placement. It is what
the solver starts from.

- **It keeps full meaning.** Types are exact, 64-bit integers included. A sort is a sort, and a repeat is a repeat.
- **It records what is known**, such as "this column is unique", "already sorted", "only grows", "has four states"
  or "at most one per method". Canopy works these out from the rules. Any back end may use or ignore them.
- **It contains nothing about a device.** A property that only makes sense for one device does not belong in it.
- **There is no common shader language.** Each back end makes its own decisions from the general form, and none works
  from another's output. Nothing is reduced to what the weakest device can do.

All the rules of a pipeline are read together, across projects. A rule library ships its plan beside its assembly,
so that another project can build on it without its source.

### 3.2 The general form

The general form is to a rule what a matrix is to a linear equation: one kind of object that every rule becomes.

- **It is uniform.** Every row becomes the same small object, and every thread does the same arithmetic on it. What a rule
  decides is data in that object, never a branch.
- **It is flat.** Objects lie in contiguous arrays, dense where the data is dense and packed where it is sparse. Nothing
  is reached by following pointers from one row to the next.
- **It is closed.** Combining two general forms gives a general form. Combining is associative, so any number of rows, and
  any number of rules, can be combined in any grouping and therefore all at once.
- **It has the fewest parts known.** Where a smallest form provably exists, such as for steps over a finite state or for
  joins with conditions, Canopy uses it.
- **It is not one shape forced on everything.** A form that would need more memory or more work than the parts it was made
  from is kept in parts.

```text
Three rules: is an operation inside a try; its size depends on that; its position is the total of the sizes before it.
Each operation becomes one matrix over (outside, inside, total). The answer to all three is one running product.
```

### 3.3 Solving

- **Facts are eliminated.** A fact that is neither an output nor needed by a part that must wait is replaced by what
  defines it, and is never computed or stored.
- **Combining kernels means combining equations.** Several general forms over the same rows compose into one, and that one
  is a single operation. It does not matter which rules or stages they came from.
- **Repeats are solved as far as they can be.** Repeats that can share their rounds become one. What provably cannot be
  solved in advance, such as facts that each need two others, remains as rounds, and as few facts as possible take part.
- **Real waits remain.** Something that needs all of its input, such as the absence of a fact, waits for it. The depth of
  a pipeline is its longest chain of such waits and not its number of rules.
- **Solving never changes a result.** The unsolved form, one step and one kernel at a time, is always available for
  debugging, and tests compare the two.

Each back end then divides the general form into kernels in the way its device runs best, within the device's limits on
size, memory and bindings.

### 3.4 As good as can be

- For every operation, Canopy records the least work and depth that could do it, the method it uses, and whether that
  method is **proven** to reach the limit or is only the **best known**. It never calls the second the first.
- What cannot be proven, such as the best way to group operations into kernels, is decided by measurement.
- Good enough is never a reason to stop. Where a better method is known, it is used.

### 3.5 When kernels are made

Kernels are generated when a pipeline is built, not on a user's machine. A few variants may cover different device
limits. The device's driver still translates them when first used. That time counts as part of a build, is spread
over all cores and is cached. Canopy therefore keeps the number and size of kernels within a budget. A host may run
a build on the CPU while the GPU's kernels are being prepared.

### 3.6 Canopy in Canopy

Canopy is itself a pure function: a list of rules goes in, and kernels or code come out. So **Canopy is written in
Canopy**.

- The C# compiler reads the rules, because they are C#. What it says about them goes in as tables.
- Everything after that is rules: checking, solving, dividing into kernels, and writing them.
- Canopy builds itself. What it built then builds it again, and both give the same bytes.

---

## 4. Running

### 4.1 One submission

The host gives Canopy the inputs, a device and a memory allowance. On a GPU, everything is recorded and submitted
once. Each kernel's amount of work comes from counts written by earlier kernels. The host waits only for the end.

**A run depends only on what it is given.** Canopy remembers nothing about a program from one run to the next. A
process of several steps is several rulesets, and the caller passes the output of one to the next.

**The caller may fix the size of the input.** What depends on that size is then worked out before the run, such as how
many rounds of a loop are recorded, and it is the same for every input up to that size. Without it, the input's own
size counts.

A run finishes in one of these ways:

| Result | Meaning |
|---|---|
| **Done** | Outputs are ready |
| **Needs more room** | Memory ran out. Reports how much is needed, as far as is known |
| **Needs more rounds** | A repeat was still producing facts when its recorded rounds ran out. Only on devices that must record a fixed number |
| **Device lost** | The device failed or was taken away |
| **Defect** | The rules broke a promise, such as two values for an `Only` fact |

Only **Done** gives outputs. Every other result gives none, and the caller decides whether to run again. After a
failure, the remaining kernels do nothing. A result says with which options another run would have what this one
lacked, or that no options would help.

### 4.2 Memory

- **Tables are placed as their sizes become known.** Canopy takes one allowance of memory for the whole run. Each
  table's size is computed on the device just before it is written, and it gets exactly that much. No table has a
  size guessed in advance, so none can overflow on its own.
- Space is reused after a table's last reader, which is known from the plan.
- Where a device limits how much memory one kernel can see, Canopy splits tables. Rules never see this.
- Canopy estimates the allowance from the input's size, or takes what the caller says an earlier run needed. The
  needed size is reported after every run.

### 4.3 Choosing a device

Canopy estimates the time for each available device and reports it with the memory required. The caller chooses. One
run uses one device from start to finish.

---

## 5. Back ends

### 5.1 What a back end provides

Each back end supplies a small set of **commands**: apply to every row, group by kind, match keys, total, running
total, sort, remove duplicates, combine by key, follow references, repeat, and write bytes.

- **Every command has a reference version** built from "apply to every row", "total" and "running total". A new back
  end needs only those three to run everything correctly.
- A back end replaces a reference version with a hand-written one only when measurement shows it matters.
- Hand-written device code exists only here.
- This limits what must be maintained. Adding or removing a back end changes no rule, no plan and no other back end.

### 5.2 The three back ends

| | WebGPU | CUDA | CPU |
|---|---|---|---|
| **For** | Every GPU, in browsers and natively | NVIDIA GPUs, natively | Every processor |
| **Repeats** | A recorded number of rounds. Rounds with no work cost almost nothing | Loops on the device until stable | Loops until stable |
| **64-bit integers** | Pairs of 32-bit values | Built in | Built in |
| **`double`** | Integer arithmetic that gives .NET's exact bits | Built in, restricted to exact operations | Built in, restricted to exact operations |
| **Needs from the user** | Nothing | The normal NVIDIA driver | Nothing |

- **CPU** has one generator for multicore and single-core SIMD, which differ only in the number of workers. It
  produces C#, so it runs under .NET or wherever IL2Native can compile it. Scalar has no generator: it runs the
  rules as written, with a plain version of each command.
- **CUDA** is chosen over WebGPU on NVIDIA hardware when its estimate is better. It must earn its place. If whole
  builds are not measurably faster with it on the same card, it is removed.
- **WebGPU** features beyond the core specification are used when present and never required.

### 5.3 Agreement

Every back end gives the same bytes for the same input, solved or unsolved. Scalar is the reference. Floating-point
operations that devices round differently are not available to rules.

---

## 6. Seeing what happens

- **Stepping.** In scalar mode rules run as the C# they are written in, under a normal debugger.
- **Tables.** Any table can be captured from any device and viewed as rows with their real names.
- **Why.** On request, Canopy records which rule and rows produced each fact. "Why is this method live?" has an
  answer.
- **Cost report.** For each rule, on each device: rows, rounds, states, memory, time and the kernel it was merged
  into. Expensive queries are visible, not hidden.
- None of these changes a result, and each costs nothing when unused.

---

## 7. Testing

- **Random programs.** Generated rules and tables run on every back end, solved and unsolved, and must agree.
- **Order.** Shuffled inputs, work sizes and schedules give the same bytes.
- **Failure.** Forced memory exhaustion, too few rounds and device loss each give the right result and no output.
- **Commands** are tested alone against the scalar version, at sizes around every device limit.
- **Repeats and trees** are compared with simple sequential versions kept only in the tests.
- **Every change** is tested on WebGPU hardware from more than one vendor, on an NVIDIA GPU through CUDA, and on the
  CPU.

---

## 8. Performance

- **Both the CPU and the GPU run the general form as well as their hardware allows.** The measure is the proven limit of
  section 3.4 and not the other device. The GPU's higher ceiling is a consequence.
- **Target:** no published method for a device is faster than the one Canopy uses there. Canopy is compared with the best
  published libraries to find out. If one is faster, Canopy's method is replaced.
- **Target:** the solved form is never slower than the unsolved one on IL2Native's pipeline. Where it is, the solution
  is wrong.
- The cost of preparing kernels is measured with a cold and a warm cache, and reported with every result.
- Time is measured from giving inputs to receiving outputs. The speed of one kernel proves nothing on its own.

---

## 9. Order of work

All of it falls within IL2Native's gate 0. In every step the language and the CPU come before the GPU, because they are
quicker to get right.

| Step | Delivers | Done when |
|---|---|---|
| **1. Language** | Tables, facts, rules, the plan, scalar | The examples in this document run and can be stepped through |
| **2. Parallel** | CPU and WebGPU, unmerged, one submission | Random programs agree on every device |
| **3. Hard problems** | Trees and repeats | Reachability and ownership over Roslyn's call graph are correct and timed on every device |
| **4. Solving** | The general form, and both back ends running it | Solved and unsolved agree. Limits and gains are recorded on the same problems |
| **5. CUDA** | The third back end | The same problems are timed against WebGPU on the same card |
| **6. Canopy in Canopy** | Canopy as rules | Canopy builds itself, and what it built gives the same bytes |

## 10. Unproven

| Believed | If it fails |
|---|---|
| Queries give enough information for good kernels | The author states more about the data, never about the device |
| Most of a compiler's rules can be solved in advance | What cannot is counted, and brought to the owner with its cost |
| Placing tables as sizes become known costs little | Tables with predictable sizes are placed in advance |
| Combining equations across stages is a large gain | Kernels follow steps, and nothing else changes |
| Preparing kernels stays quick with a whole compiler's worth of them | Fewer, more general kernels, or running on the CPU until they are ready |
| CUDA clearly beats WebGPU on the same card | CUDA is removed |
