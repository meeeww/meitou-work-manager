using System.Numerics;
using Meitou.Data.Gameplay.Ai;
using Meitou.Data.Gameplay.Bodies;
using Meitou.Simulation;
using Meitou.Simulation.Ai;
using Meitou.Simulation.Movement;

namespace WorkManager;

// Priorities and stations for one person or one squad. A person's own win over their squad's, and those over everyone's. Whoever moves to
// another squad gets that one's. With none set, everything is assigned as it is without this
sealed partial class WorkSystem
{
    readonly Dictionary<ulong, OwnPlan> _ownPeople = [];    // by lasting id
    readonly Dictionary<int, OwnPlan> _ownSquads = [];      // by squad id. Those are new after every load, so the save knows a squad by its members
    readonly List<(ulong[] Members, OwnPlan Own)> _savedSquads = [];   // from the save, until the first solve finds which squads they are
    World? _world;

    void SetOwn(WorkEdit edit, Func<OwnPlan, OwnPlan> change)
    {
        if (edit.C == 0) SetOwn(_ownPeople, edit.Person, change(_ownPeople.GetValueOrDefault(edit.Person, OwnPlan.None)));
        else SetOwn(_ownSquads, (int)edit.Person, change(_ownSquads.GetValueOrDefault((int)edit.Person, OwnPlan.None)));
    }

    static void SetOwn<T>(Dictionary<T, OwnPlan> all, T id, OwnPlan own) where T : notnull
    {
        if (own.Empty) all.Remove(id);
        else all[id] = own;
    }

    static bool Custom(Person p) => p.Order is not null || p.Pin is not null;

    // Whether someone goes off to harvest or fill this one before their own work. Not when they're kept at their station, or when their own
    // priorities put the work they have above it
    bool Leaves(Person p, Station s, List<Station> stations)
    {
        if (!Custom(p) || stations.Find(x => x.Assigned.Contains(p)) is not { } at) return true;
        return at.Config.Site != p.Pin && (p.Order is null || Rank(p, s) <= Rank(p, at));
    }

    // Gives a place to whoever is kept at a station, then to everyone with their own priorities: the first category of theirs that has a free place
    // they fit. When two want the same place the better one gets it, and the other goes on to their next. Returns who is still without a place
    // and goes by everyone's priorities
    List<Person> PlaceOwn(List<Station> stations, List<Person> people)
    {
        if (!people.Exists(Custom)) return people;
        var rest = new List<Person>(people);

        // The player picked them for it, so the station's skill rule and worker count don't matter, only that there's room
        foreach (var at in stations.Where(s => !s.Auto && s.Config.Rule != StationRule.Off))
        {
            var kept = people.Where(p => p.Pin == at.Config.Site && p.Takes(at) && !(at.Dummy && p.Skill(at.Data.Stat) >= at.Cap))
                .OrderBy(p => p.OwnPin ? 0 : 1).ThenByDescending(p => p.Skill(at.Data.Stat)).ThenBy(p => p.Slot)
                .Take(Math.Max(0, at.Max - at.Assigned.Count)).ToList();
            at.Assigned.AddRange(kept);
            foreach (var p in kept) rest.Remove(p);
        }
        if (!rest.Exists(p => p.Order is not null)) return rest;

        var places = new List<(Station Station, int Worker)>();
        foreach (var kind in stations.Where(s => !s.Auto).GroupBy(s => s.Kind))
            places.AddRange(Places([.. kind]).Where(x => x.Worker >= x.Station.Assigned.Count && x.Worker < (_autoPlan ? x.Station.Max : Math.Min(x.Station.Config.Workers, x.Station.Max))));

        // Specialists without their own priorities keep their claim on a bench that uses their best skill
        var skilled = stations.Where(s => !s.Dummy && !s.Auto && s.Data.Stat > 0 && s.Config.Rule is StationRule.Best or StationRule.AtLeast).ToList();
        var wants = new Dictionary<Person, List<int>>();
        foreach (var p in rest)
        {
            var mine = Enumerable.Range(0, places.Count).Where(i => Fits(places[i].Station, p));
            if (p.Order is not null) wants[p] = [.. mine.OrderBy(i => Rank(p, places[i].Station))];
            else if (skilled.Count > 0 && skilled.Max(s => p.Skill(s.Data.Stat)) is >= SpecialistSkill and var best)
                wants[p] = [.. mine.Where(i => skilled.Contains(places[i].Station) && p.Skill(places[i].Station.Data.Stat) >= best)];
        }

        var holds = new Person?[places.Count];
        var next = wants.Keys.ToDictionary(p => p, _ => 0);
        var asking = new Queue<Person>(wants.Keys.OrderBy(p => p.Slot));
        while (asking.TryDequeue(out var p))
        {
            while (next[p] < wants[p].Count)
            {
                int i = wants[p][next[p]++];
                if (holds[i] is { } other && !Better(places[i].Station, p, other)) continue;
                if (holds[i] is { } out_) asking.Enqueue(out_);
                holds[i] = p;
                break;
            }
        }
        for (int i = 0; i < places.Count; i++)
        {
            if (holds[i] is not { } p) continue;
            places[i].Station.Assigned.Add(p);
            rest.Remove(p);
        }
        rest.RemoveAll(p => p.Order is not null);   // nothing they'd do has room
        return rest;
    }

    // The game knows the job someone is on by its place in their list. With a new list it takes whatever is in that place now for the job they're on,
    // so they'd stay at their old station, also at one they never work at. This points it to the right place, or ends the job when it's gone
    static void DropOldWork(World world, Person person)
    {
        var cold = person.Cold;
        if (cold.Running is not { Source: TaskSource.Job, Implicit: false, Job: >= 0, Row: TaskType.OperateMachinery or TaskType.UseTrainingDummy } run
            || cold.OperateSite is not { } site || !run.Runs((CharacterTask)world.Characters.Next[person.Slot].Task)) return;
        int at = cold.Jobs.FindIndex(j => j.Type == run.Row && j.Site == site);
        if (at < 0) TaskStart.End(world, person.Slot, TaskEnd.Done);
        else if (at != run.Job) cold.Running = run with { Job = at };
    }

    static bool Better(Station s, Person a, Person b)
    {
        float by = a.Skill(s.Data.Stat) - b.Skill(s.Data.Stat);
        return by == 0 ? a.Slot < b.Slot : s.Config.Rule == StationRule.Lowest ? by < 0 : by > 0;
    }

    // After a load: each saved squad is the one most of its members are in now. Squads that are gone take their priorities with them
    void FindSquads(World world)
    {
        foreach (var (members, own) in _savedSquads)
        {
            var now = members.Select(m => world.LastingIds.Find(new LastingId(m)))
                .Select(id => !id.IsNone && world.Characters.TryResolveNext(id, out int slot) ? world.Characters.Cold(slot)?.SquadId : null)
                .OfType<int>().GroupBy(id => id).OrderByDescending(g => g.Count()).ThenBy(g => g.Key).FirstOrDefault();
            if (now is not null) _ownSquads.TryAdd(now.Key, own);
        }
        _savedSquads.Clear();
        foreach (int gone in _ownSquads.Keys.Where(id => world.Squads.Find(id) is null).ToList()) _ownSquads.Remove(gone);
    }

    // A station that was torn down keeps nobody. Else a person's old one would stand in the way of their squad's, and nothing shows it's there
    void DropLostPins(World world)
    {
        foreach (var (id, own) in _ownPeople.Where(x => Lost(x.Value)).ToList()) SetOwn(_ownPeople, id, own with { Pin = null });
        foreach (var (id, own) in _ownSquads.Where(x => Lost(x.Value)).ToList()) SetOwn(_ownSquads, id, own with { Pin = null });

        bool Lost(OwnPlan own) => own.Pin is { } site && world.Buildings.Find(site) is null;
    }

    // Comes after everything older versions know about, and only when there's something to save. They don't read this far, so a save still opens
    // there with all its other settings
    const int OwnMark = 0x4E574F57;   // "WOWN"

    void WriteOwn(BinaryWriter w)
    {
        var squads = _savedSquads.Concat(_ownSquads.OrderBy(pair => pair.Key).Select(pair => (Members(pair.Key), pair.Value))).Where(x => x.Item1.Length > 0).ToList();
        if (_ownPeople.Count == 0 && squads.Count == 0) return;
        w.Write(OwnMark);
        w.Write(1);
        w.Write(_ownPeople.Count);
        foreach (var (id, own) in _ownPeople.OrderBy(pair => pair.Key))
        {
            w.Write(id);
            Own(w, own);
        }
        w.Write(squads.Count);
        foreach (var (members, own) in squads)
        {
            w.Write(members.Length);
            foreach (ulong id in members) w.Write(id);
            Own(w, own);
        }
    }

    ulong[] Members(int squad) => _world?.Squads.Find(squad) is not { } found ? [] : [.. found.Members
        .Select(id => _world.Characters.TryResolveNext(id, out int slot) ? _world.Characters.Cold(slot)?.LastingId.Value ?? 0 : 0).Where(id => id != 0).Order()];

    void ClearOwn()
    {
        _ownPeople.Clear();
        _ownSquads.Clear();
        _savedSquads.Clear();
    }

    void ReadOwn(BinaryReader r)
    {
        if (r.BaseStream.Length - r.BaseStream.Position < 8 || r.ReadInt32() != OwnMark || r.ReadInt32() != 1) return;
        try { ReadOwnParts(r); }
        catch (Exception e) when (e is IOException or FormatException)
        {
            // Everything before this was read fine, so only these are lost
            ClearOwn();
            Console.Error.WriteLine($"Work manager: priorities for people and squads not read: {e.Message}");
        }
    }

    void ReadOwnParts(BinaryReader r)
    {
        for (int i = r.ReadInt32(); i > 0; i--)
        {
            ulong id = r.ReadUInt64();
            SetOwn(_ownPeople, id, Own(r));
        }
        for (int i = r.ReadInt32(); i > 0; i--)
        {
            var members = new List<ulong>();
            for (int j = r.ReadInt32(); j > 0; j--) members.Add(r.ReadUInt64());
            _savedSquads.Add(([.. members], Own(r)));
        }
    }

    static void Own(BinaryWriter w, OwnPlan own)
    {
        w.Write(own.Order is null ? -1 : Categories.Pack(own.Order));
        w.Write(own.Never);
        w.Write(own.Pin ?? "");
    }

    static OwnPlan Own(BinaryReader r)
    {
        var own = OwnPlan.None.With(Categories.Unpack(r.ReadInt32()), r.ReadInt32());
        return r.ReadString() is { Length: > 0 } pin ? own with { Pin = pin } : own;
    }
}
