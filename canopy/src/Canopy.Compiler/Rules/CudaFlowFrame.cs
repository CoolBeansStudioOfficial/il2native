using Canopy.Cuda;

namespace Canopy.Compiler.Rules;

/// <summary>
/// The frame of the kernel for a repeat that has no rounds. The tables of the facts are the queue: a block takes some rows that nobody has
/// taken yet. What it does with them is on a stack of tasks, each of which is a part of a rule and a number of rows for it. In each step the
/// block's threads share the uppermost of these, one row for each thread. So all have something to do, however many rows meet each other. What a
/// row leads to is a new task, or a fact that goes into its table at once.
/// </summary>
/// <remarks>
/// Chen and others ("Atos", ICPP 2022) found blocks that share out their work the fastest without rounds, on small and on large graphs. A task with
/// very many rows is a job for all blocks.
/// </remarks>
static class CudaFlowFrame
{
    /// <summary>From how many rows on a task is for all blocks.</summary>
    const int LargeJob = 4096;

    /// <summary>What says that two rules give something different, or that a row is nested too deep.</summary>
    static readonly string Wrong = Of("§grown§u", CudaFlowing.Wrong);

    const string Stop = "counted(0u)";

    static string Counter(int line) => $"counted({line}u)";

    /// <summary>One of the counters that each source of rows has.</summary>
    static string Of(string source, int which) => $"counted({CudaFlowing.Sources + which}u + {CudaFlowing.Each}u * {source})";

    static string OfSource(string source, int which) => Of(source, which);

    /// <summary>
    /// The functions with which the threads of a warp put facts into a table, if they are not there. Whoever claims the place of one writes it.
    /// Others with the same fact wait until that is done, but not before those of their own warp who claimed one have written theirs. The
    /// warp's new rows are next to each other. If the place holds all of the fact, nobody has to wait. What finds a row comes after everything that
    /// the row says, and the row is taken only after that.
    /// </summary>
    static readonly string Inserting = $$"""
        §for grown§
        // A lane looks for a place (1), has claimed one (2), waits for who has (3), had no room (4) or is done (0).
        void insert§grown§(bool is_mine) {
            uint turn = is_mine ? 1u : 0u;
            §for better§
            uint better_ = none;
            uint listed_ = none;
            §end§
            §if nested§
            if (is_mine && (int)x§depth§ > §deepest§) { write({{Wrong}}, 2u); turn = 0u; }
            §end§
            §if keyed§
            ulong key = §if paired§((ulong)x§one§ << 32) | (ulong)x§two§§else§(ulong)x§one§§end§;

            // The last two places are only for the keys that say that a place is empty, or that what claimed it had no room.
            var places = §size slots_of§ / 2u - 2u;
            var slots_ = (live ulong*)§slots_of§;
            var place = place_of_key(key, places);
            if (key >= gone) {
                place = places + (uint)(key - gone);
                key = 0ul;
            }
            uint mine_ = 0u;
            §end§
            §if hashed§
            uint hash = 0u;
            §for word§
            hash = hash_word(hash, x§register§);
            §end§
            var places = §size slots_of§ / 2u;
            var slots_ = (live ulong*)§slots_of§;
            var place = hash % places;
            §end§
            uint rounds_ = 0u;
            §if placed§
            var place_ = §index§ + (turn != 0u ? x§one§ : 0u);
            §end§
            while (true) {
                §if keyed§
                while (turn == 1u) {
                    var other = read(&slots_[place]);
                    if (other == empty) {
                        other = atomicCas(&slots_[place], empty, key);
                        if (other == empty) {
                            turn = 2u;
                            mine_ = place;
                        }
                    }
                    if (other == key) { turn = 0u; }
                    place += 1u;
                    if (place >= places) {
                        // Once a table is full, facts without a row may have taken all places. Lanes that have claimed one count it only when no lane of their
                        // warp looks any longer. So where more threads than there are places come at the same time, all can be taken before anybody has found
                        // that the table is full, and whoever has gone round it says so.
                        place = 0u;
                        if (turn == 1u) {
                            if (rounds_ != 0u) { atomicOr({{Stop}}, 1u); turn = 4u; }
                            else { if (read({{Stop}}) != 0u) { turn = 4u; } }
                            rounds_ += 1u;
                        }
                    }
                }
                §end§
                §if hashed§
                while (turn == 1u) {
                    var other = read(&slots_[place]);
                    if (other == empty) {
                        other = atomicCasOrdered(&slots_[place], empty, ((ulong)hash << 32) | busy);
                        if (other == empty) {
                            turn = 2u;
                            break;
                        }
                    }
                    if ((uint)(other >> 32) == hash) {
                        var held = (uint)acquire(&slots_[place]);
                        if (held == busy) {
                            turn = 3u;
                            break;
                        }
                        if (§for word§§unless first§ && §end§§column§[held] == x§register§§end§) {
                            §for other§
                            if (§column§[held] != x§register§) { write({{Wrong}}, 1u); }
                            §end§
                            §for better§
                            better_ = held;
                            §end§
                            turn = 0u;
                            break;
                        }
                    }
                    place += 1u;
                    if (place == places) {
                        // As above.
                        place = 0u;
                        if (rounds_ != 0u) { atomicOr({{Stop}}, 1u); turn = 4u; }
                        else { if (read({{Stop}}) != 0u) { turn = 4u; } }
                        rounds_ += 1u;
                    }
                }
                §end§
                §if placed§
                if (turn == 1u) {
                    var held = acquire(place_);
                    if (held == none) { held = atomicCasOrdered(place_, none, busy); if (held == none) { turn = 2u; } }
                    if (turn == 1u) {
                        if (held == busy) { turn = 3u; }
                        else {
                            §for other§
                            if (§column§[held] != x§register§) { write({{Wrong}}, 1u); }
                            §end§
                            §for better§
                            better_ = held;
                            §end§
                            turn = 0u;
                        }
                    }
                }
                §end§
                var claimed = ballot(turn == 2u);
                if (claimed != 0u) {
                    uint from = 0u;
                    if (lane == 0u) { from = atomicAdd({{Of("§grown§u", CudaFlowing.Made)}}, popc(claimed)); }
                    from = shuffle(from, 0u);
                    var is_new = false;
                    if (turn == 2u) {
                        var row = from + popc(claimed & ((1u << lane) - 1u));
                        if (row >= §size ready§) {
                            atomicOr({{Stop}}, 1u);
                            §if keyed§
                            write(&slots_[mine_], mine_ >= places ? empty : gone);
                            §end§
                            §if placed§
                            release(place_, none);
                            §end§
                            turn = 4u;
                        } else {
                            §for held§
                            §column§[row] = x§register§;
                            §end§
                            §for better§
                            §if awaited§
                            §pending§[row] = 1u;
                            listed_ = row;
                            §end§
                            §end§
                            var i = (int)row;
                            §for index§
                            {
                                §lines§
                                var head_ = &§heads§[§hash§ % §size heads§];
                                {{Before("§next§")}}
                            }
                            §end§
                            §if hashed§
                            release(&slots_[place], ((ulong)hash << 32) | row);
                            §end§
                            §if placed§
                            release(place_, row);
                            §end§
                            §if listed§
                            {
                                var head_ = &§first§[x§one§];
                                {{Before("§follower§")}}
                            }
                            atomicAdd(&§count_of§[x§one§], 1u);
                            §end§
                            release(&§ready§[row], 1u);
                            is_new = true;
                            turn = 0u;
                        }
                    }
                    §if awaited§
                    var there = popc(ballot(is_new));
                    if (lane == 0u && there != 0) { atomicAdd({{Of("§grown§u", CudaFlowing.Waiting)}}, (uint)there); }
                    §end§
                }
                if (!any(turn == 3u)) { break; }
                if (turn == 3u) { turn = read({{Stop}}) != 0u ? 4u : 1u; }
            }
            if (turn == 4u) { is_failed = true; }
            §for better§

            // A better value takes the place of the one that is there. The row is then listed to be taken again, unless it is listed already. Whoever takes a
            // row says so before looking at its value, so of someone who improves it and someone who takes it at least one sees the other.
            if (better_ != none) {
                var new_ = (§type§)x§given§;
                §if least§
                var is_better = new_ < atomicMin((live §type§*)&§value§[better_], new_);
                §else§
                var is_better = new_ > atomicMax((live §type§*)&§value§[better_], new_);
                §end§
                §if awaited§
                if (is_better) {
                    fence();
                    if (atomicExchangeOrdered(&§pending§[better_], 1u) == 0u) { listed_ = better_; }
                }
                §end§
            }
            §if awaited§
            var enters = ballot(listed_ != none);
            if (enters != 0u) {
                uint to = 0u;
                if (lane == 0u) { to = atomicAdd({{Of("§grown§u", CudaFlowing.Listed)}}, popc(enters)); }
                to = shuffle(to, 0u) + popc(enters & ((1u << lane) - 1u));
                var fits = listed_ != none && to < §size list§;
                if (fits) { release(&§list§[to], listed_); }

                // Without room the row stays as one to be listed, which happens before the kernel goes on.
                if (any(listed_ != none && !fits)) { if (lane == 0u) { atomicOr({{Stop}}, 1u); } }
                var entered = popc(ballot(fits));
                if (lane == 0u && entered != 0) { atomicAdd({{Of("§grown§u", CudaFlowing.Waiting)}}, (uint)entered); }
            }
            §end§
            §end§
        }
        §end§

        """;

    /// <summary>What follows a row in its list is there before the list begins with the row.</summary>
    static string Before(string next) => $"var after_ = read(head_); while (true) {{ {next}[row] = after_; var now = atomicCasOrdered(head_, after_, row); if (now == after_) {{ break; }} after_ = now; }}";

    /// <summary>
    /// The parts of rules. Each is given the rows met before the one that it is for, and that one. Parts that are the same but for a column or
    /// two are there once, and are told the columns.
    /// </summary>
    const string Parts = """
        §for task§
        void run§label§(uint row§for met§, uint m§met§§end§, uint one) {
            var i = (int)§if begins§one§else§row§end§;
            §for found§
            var g§found§ = (int)§text§;
            §end§
            §if lists§
            after = read(&§if follows§told_after§else§§after§§end§[one]);
            §end§
            §lines§
            §if goes§
            next_what = §if leads§told_what§else§§next§u§end§;
            next_row = §if begins§one§else§row§end§;
            §for passed§
            next_m§passed§ = §text§;
            §end§
            §end§
        }
        §end§

        """;

    public static readonly string Text = CudaFrames.Columns + $$"""
        const uint TASKS = §room§u;
        const uint USUAL = §usual§u;
        const uint busy = 0xfffffffeu;
        const ulong empty = 0xfffffffffffffffful;
        {{CudaFlowing.Keys}}

        // The tasks: which part of a rule, the row that it began with, the rows that were met since then, and which rows it is for now.
        §for array§
        shared uint §name§_[TASKS];
        §end§
        shared uint places_[256];
        shared uint told_[8];
        shared ulong sums_[8];
        §if counts§
        shared uint made_[§rules§];
        §end§

        // What a part of a rule leaves: the rows that the next part is for, or which fact is in the registers. And the row after the one it was for.
        own uint next_what;
        own uint next_row;
        §for met§
        own uint next_m§met§;
        §end§
        own uint next_first;
        own uint next_count;
        own uint after;
        own uint target;
        own uint made_by;
        own bool is_failed;
        own uint block_sum;

        §for register§
        own §kind§ x§register§;
        §end§
        §for renamed§
        own §pointer like§ c§name§;
        own uint n§name§;
        §end§
        own live uint* told_after;
        own uint told_what;


        """ + CudaFrames.Called + $$"""
        live uint* counted(uint line) { return §control§ + {{CudaFlowing.Line}}u * line; }
        live ulong* counted_wide(uint line) { return (live ulong*)counted(line); }

        // The sum of a number over the threads before each, and in block_sum over all.
        uint before_in_block(uint number) {
            var sum = warp_sum(number);
            var whole = shuffle(sum, 31u);
            sync();
            if (lane == 0u) { warp_sums[warp] = whole; }
            sync();
            uint before = 0u;
            uint all_ = 0u;
            for (uint i = 0u; i < 8u; i++) {
                if (i == warp) { before = all_; }
                all_ += warp_sums[i];
            }
            block_sum = all_;
            return before + sum - number;
        }
        void put_task(uint at_, uint what, uint row§for met§, uint m§met§§end§, uint first, uint count) {
            §for array§§name§_[at_] = §name§; §end§
        }


        """ + Inserting + Parts + $$"""
        void run(uint what, uint row§for met§, uint m§met§§end§, uint one) {
            uint which = 0u;
            §for branch§
            §if opens§
            if (what < §below§u) {
            §end§
            §if turns§
            } else {
            §end§
            §if closes§
            }
            §end§
            §if alone§
            run§label§(row§for met§, m§met§§end§, one);
            §end§
            §if shared§
            §for told§c§#name§ = §column§; §if checked§n§#name§ = §size length§; §end§§end§§if follows§told_after = §after§; §end§§if leads§told_what = §next§u; §end§which = §label§u + 1u;
            §end§
            §end§
            §for task§
            §if shared§
            if (which == §label§u + 1u) { run§label§(row§for met§, m§met§§end§, one); }
            §end§
            §end§
        }

        // The row that a first part of a rule is for. It can be taken a little before all of it is written. Of facts whose values improve, places in the
        // list of those rows are taken that are new or better than they were.
        uint await_row(uint what, uint one) {
            uint row = one;
            §for wait§
            §if opens§
            if (what < §below§u) {
            §end§
            §if turns§
            } else {
            §end§
            §if closes§
            }
            §end§
            §if alone§
            §if listed§
            while (true) { row = acquire(&§list§[one]); if (row != none) { break; } }
            atomicExchangeOrdered(&§pending§[row], 0u);
            §else§
            while (acquire(&§ready§[row]) == 0u) { }
            §end§
            §end§
            §end§
            return row;
        }
        §if improves§

        // Has the row of a first part listed again before the kernel goes on, if such rows are in a list. It is given by its place there, or itself.
        bool list_again(uint what, uint one, bool is_place) {
            var is_listed = false;
            §for wait§
            §if opens§
            if (what < §below§u) {
            §end§
            §if turns§
            } else {
            §end§
            §if closes§
            }
            §end§
            §if alone§
            §if listed§
            uint row = one;
            while (is_place) { row = acquire(&§list§[one]); if (row != none) { break; } }
            write(&§pending§[row], 1u);
            is_listed = true;
            §end§
            §end§
            §end§
            return is_listed;
        }
        §end§
        uint first_use(uint source) { §for source§if (source == §source§u) { return §first_use§u; } §end§return §uses§u; }
        ulong rows_of(uint source) { §for source§§if stated§if (source == §source§u) { return §rows§; } §end§§end§ return 0ul; }

        // Rows of a task that is for all blocks. Whoever takes some says so before it reads which task that is. A place is free again once all have.
        live uint* job_at(uint number) { return (live uint*)words(3u) + {{CudaFlowing.JobWords}}u * (number % {{CudaFlowing.MostJobs}}u); }
        bool share_out(uint what, uint row§for met§, uint m§met§§end§, uint first, uint count) {
            var number = read({{Counter(CudaFlowing.Jobs)}});
            var job = job_at(number);
            if (acquire(job + 4) != 0u) { return false; }
            if (atomicCas({{Counter(CudaFlowing.Jobs)}}, number, number + 1u) != number) { return false; }
            atomicAdd(counted_wide({{CudaFlowing.Extra}}u), (ulong)count);
            §for array§write(job + 5 + §array§, §name§); §end§
            write((live ulong*)job + 1, (ulong)count);
            atomicExchangeOrdered((live ulong*)job, (ulong)count);
            release(job + 4, number + 1u);
            return true;
        }

        // Whether nothing is left to do. What is done is added after all that it led to is there. So if as much was done as there is now, there was no more then either.
        bool is_all_done() {
            if (tid == 0u) { sums_[0] = acquire(counted_wide({{CudaFlowing.Done}}u)); }
            sync();
            var done = sums_[0];
            sync();
            fence();
            ulong mine = tid == 255u ? read(counted_wide({{CudaFlowing.Extra}}u)) : 0ul;
            if (tid < §facts§u) { if (first_use(tid) != first_use(tid + 1u)) { mine = (ulong)read({{OfSource("tid", CudaFlowing.Made)}}); } }
            else if (tid < §sources§u) { mine = rows_of(tid); }
            §for grown§
            §for better§
            §if awaited§
            if (tid == §grown§u) { mine = (ulong)read({{Of("§grown§u", CudaFlowing.Listed)}}); }
            §end§
            §end§
            §end§
            mine = shuffle(warp_sum_wide(mine), 31u);
            if (lane == 0u) { sums_[warp] = mine; }
            sync();
            ulong all_ = 0ul;
            for (uint i = 0u; i < 8u; i++) { all_ += sums_[i]; }
            sync();
            return all_ == done;
        }

        kernel(256) {
            var team = (uint)at(4u);
            if (is_idle() || block >= team) { return; }
            find_columns();
            §if counts§
            for (uint i = tid; i < §rules§u; i += 256u) { made_[i] = 0u; }
            §end§
            var end = clock() + at(5u);
            var picked = words(0u);
            var given = (uint)at(1u);
            var has_given = given != 0u;
            uint flags = 0u;
            uint size = 0u;
            ulong credits = 0ul;
            while (true) {
                // How many rows the uppermost tasks have, and whether to stop.
                uint flag = 0u;
                if (tid == 0u) {
                    flag = read({{Counter(CudaFlowing.Stop)}});
                    if (block == 0u && flag == 0u) { if (clock() > end) { atomicOr({{Counter(CudaFlowing.Stop)}}, 1u); } }
                }
                uint number = 0u;
                if (tid < size) { number = min(count_[size - 1u - tid], 256u); }
                var place = before_in_block(number);
                var total = block_sum;
                places_[tid] = place;
                if (tid == 0u) { told_[0] = flag; }
                sync();
                flags = told_[0];
                if (flags != 0u) { break; }

                if (total < 256u) {
                    // Not all threads have something to do. First come tasks that were put down before tables got larger.
                    if (size == 0u && has_given) {
                        if (tid == 0u) { told_[1] = atomicAdd({{Counter(CudaFlowing.PickedUp)}}, 256u); }
                        sync();
                        var from = told_[1];
                        if (from >= given) { has_given = false; }
                        else {
                            size = min(given - from, 256u);
                            credits += (ulong)size;
                            if (tid < size) {
                                var task = picked + §size§u * (from + tid);
                                §for array§§name§_[tid] = task[§array§]; §end§
                            }
                        }
                        sync();
                        continue;
                    }

                    // Each thread asks one source of rows, and one asks for jobs.
                    uint got = 0u;
                    uint from = 0u;
                    uint use = 0u;
                    uint used = 0u;
                    uint row = 0u;
                    §for met§
                    uint m§met§ = 0u;
                    §end§
                    if (tid < §sources§u) {
                        use = first_use(tid);
                        used = first_use(tid + 1u) - use;
                        if (tid >= §facts§u) {
                            var rows = rows_of(tid);
                            var taken = counted_wide({{CudaFlowing.Sources + CudaFlowing.Taken}}u + {{CudaFlowing.Each}}u * tid);
                            if (rows != 0ul) {
                                if (read(taken) < rows) {
                                    var some = min(max(rows / (ulong)(team * 4u), 32ul), 65536ul);
                                    var old = atomicAdd(taken, some);
                                    if (old < rows) {
                                        got = (uint)min(some, rows - old);
                                        from = (uint)old;
                                    }
                                }
                            }
                        } else if (used != 0u) {
                            var waiting = {{OfSource("tid", CudaFlowing.Waiting)}};
                            var there = (int)read(waiting);
                            if (there > 0) {
                                // Who gets fewer rows than it asked for gives the rest back. So everyone who gets some has them alone.
                                var some = min(max((uint)there / team, 32u), 4096u);
                                var old = (int)atomicAdd(waiting, 0u - some);
                                if (old > 0) { got = min((uint)old, some); }
                                if (got != some) { atomicAdd(waiting, some - got); }
                                if (got != 0u) { from = atomicAdd({{OfSource("tid", CudaFlowing.Taken)}}, got); }
                            }
                        }
                    } else if (tid == 255u) {
                        var number_ = read({{Counter(CudaFlowing.FirstJob)}});
                        if ((int)(read({{Counter(CudaFlowing.Jobs)}}) - number_) > 0) {
                            var job = job_at(number_);
                            if (acquire(job + 4) == number_ + 1u) {
                                var left = (long)read((live ulong*)job);
                                if (left > 0l) {
                                    var some = min(max((ulong)left / (ulong)team, 256ul), 65536ul);
                                    left = (long)atomicAddOrdered((live ulong*)job, 0ul - some);
                                    if (left > 0l) {
                                        got = (uint)min((ulong)left, some);
                                        use = read(job + 5);
                                        used = 1u;
                                        row = read(job + 6);
                                        from = read(job + 7) + (uint)left - got;
                                        §for met§
                                        m§met§ = read(job + 9 + §met§);
                                        §end§
                                        if (atomicAddOrdered((live ulong*)job + 1, 0ul - (ulong)got) == (ulong)got) { release(job + 4, 0u); }
                                    }
                                    left -= (long)some;
                                }
                                if (left <= 0l) { atomicCas({{Counter(CudaFlowing.FirstJob)}}, number_, number_ + 1u); }
                            }
                        }
                    }

                    if (got == 0u) { used = 0u; }
                    var to = size + before_in_block(used);
                    for (uint u = 0u; u < used; u++) { put_task(to + u, use + u, row§for met§, m§met§§end§, from, got); }
                    size += block_sum;
                    var is_more = block_sum != 0u;
                    before_in_block(got);
                    credits += (ulong)block_sum;
                    if (is_more) { continue; }
                    if (total == 0u) {
                        if (credits != 0ul) {
                            if (tid == 0u) { atomicAddOrdered(counted_wide({{CudaFlowing.Done}}u), credits); }
                            credits = 0ul;
                        }

                        // Some find out for all. The others look less often, because so many at once would hold up who has something to do.
                        if (block < 4u) {
                            // Whoever stops for a full table or for time lists rows again without counting them, so then as much can be done as there is though they are left.
                            // That it goes on was said before, and has to stay.
                            if (is_all_done()) { if (tid == 0u) { atomicCas({{Counter(CudaFlowing.Stop)}}, 0u, 2u); } }
                        } else {
                            pause(64u + 16u * block);
                        }
                        continue;
                    }
                }

                // Every thread finds its row among those of the tasks. Each may leave two tasks more than there were. If there is no room for so many, fewer threads
                // work, and in the end one alone. That goes on with what it led to last, so there are never more than two for each part of a rule.
                uint work = 1u;
                if (size + 2u <= USUAL) { work = min(min(total, (USUAL - size) / 2u), 256u); }
                uint what = none;
                uint row = 0u;
                uint one = 0u;
                uint low = 0u;
                §for met§
                uint m§met§ = 0u;
                §end§
                if (tid < work) {
                    for (uint far = 128u; far > 0u; far = far / 2u) { if (places_[low + far] <= tid) { low += far; } }
                    var task = size - 1u - low;
                    what = what_[task];
                    row = row_[task];
                    §for met§
                    m§met§ = m§met§_[task];
                    §end§
                    one = first_[task] + tid - places_[low];
                }
                sync();
                if (tid + 1u == work) {
                    // All tasks above that of the last thread are done, and perhaps that one.
                    var task = size - 1u - low;
                    var taken = work - places_[low];
                    if (taken == count_[task]) { low += 1u; }
                    else {
                        first_[task] += taken;
                        count_[task] -= taken;
                    }
                    told_[2] = low;
                }
                sync();
                size -= told_[2];

                // Of two rows that belong together, one then sees what finds the other.
                §if awaits§
                if (any(what < §begun§u)) { if (what < §begun§u) { one = await_row(what, one); } fence(); }
                §end§
                next_count = 0u;
                after = none;
                target = none;
                made_by = none;
                is_failed = false;
                if (what != none) { run(what, row§for met§, m§met§§end§, one); }
                §for grown§
                if (any(target == §grown§u)) { insert§grown§(target == §grown§u); }
                §end§
                if (is_failed) {
                    // There was no room, so this is done again.
                    §if improves§
                    var is_listed = false;
                    if (what < §begun§u) { is_listed = list_again(what, one, false); }
                    §end§
                    next_what = what;
                    next_row = row;
                    §for met§
                    next_m§met§ = m§met§;
                    §end§
                    next_first = one;
                    next_count = §if improves§is_listed ? 0u : §end§1u;
                    after = none;
                    made_by = none;
                }
                    §if counts§
                var makers = ballot(made_by != none);
                while (makers != 0u) {
                    var maker = shuffle(made_by, ctz(makers));
                    var same = ballot(made_by == maker);
                    if (lane == 0u) { atomicAdd(&made_[maker], popc(same)); }
                    makers = makers & ~same;
                }
                    §end§
                if (next_count >= {{LargeJob}}u) { if (share_out(next_what, next_row§for met§, next_m§met§§end§, next_first, next_count)) { next_count = 0u; } }
                var goes = next_count != 0u ? 1u : 0u;
                var follows = after != none ? 1u : 0u;

                // The first threads had the uppermost tasks, and what comes of these is uppermost again.
                var mine = before_in_block(goes + follows);
                var top = size + block_sum - mine;
                if (goes != 0u) { put_task(top - 1u, next_what, next_row§for met§, next_m§met§§end§, next_first, next_count); }
                if (follows != 0u) { put_task(top - 1u - goes, what, row§for met§, m§met§§end§, after, 1u); }
                size += block_sum;
                sync();
            }

            if ((flags & 1u) != 0u) {
                // A table is full, or this kernel has taken long enough. What is not done is put down for whoever goes on, with what others put down before.
                var put = words(2u);
                §if improves§

                // Rows from lists are listed again instead, because lists begin anew.
                uint kept = 0u;
                for (uint i = 0u; i < size; i++) {
                    var is_listed = false;
                    if (what_[i] < §begun§u) { for (uint at_ = tid; at_ < max(count_[i], 256u); at_ += 256u) { is_listed = list_again(what_[i], first_[i] + min(at_, count_[i] - 1u), true); } }
                    sync();
                    if (!is_listed) {
                        if (tid == 0u) { §for array§§name§_[kept] = §name§_[i]; §end§ }
                        kept += 1u;
                    }
                    sync();
                }
                size = kept;
                §end§
                if (tid == 0u) {
                    told_[1] = atomicAdd({{Counter(CudaFlowing.PutDown)}}, size);
                    if (size != 0u) { atomicAdd(counted_wide({{CudaFlowing.Extra}}u), (ulong)size); }
                    if (credits != 0ul) { atomicAddOrdered(counted_wide({{CudaFlowing.Done}}u), credits); }
                }
                sync();
                var to = told_[1];
                for (uint i = tid; i < size; i += 256u) {
                    var task = put + §size§u * (to + i);
                    §for array§task[§array§] = §name§_[i]; §end§
                }
                while (has_given) {
                    sync();
                    if (tid == 0u) {
                        told_[1] = atomicAdd({{Counter(CudaFlowing.PickedUp)}}, 256u);
                        if (told_[1] < given) { told_[2] = atomicAdd({{Counter(CudaFlowing.PutDown)}}, min(given - told_[1], 256u)); }
                    }
                    sync();
                    var from = told_[1];
                    if (from >= given) { break; }
                    if (from + tid < given) {
                        var task = picked + §size§u * (from + tid);
                        var other = put + §size§u * (told_[2] + tid);
                        for (uint i = 0u; i < §size§u; i++) { other[i] = task[i]; }
                    }
                }
            }
            §if counts§
            sync();
            for (uint i = tid; i < §rules§u; i += 256u) { if (made_[i] != 0u) { atomicAdd(&§control§[§numbers§u + i], made_[i]); } }
            §end§
        }
        """;
}
