using System.Diagnostics;
using System.Numerics;
using Robust.Server;
using Robust.Server.GameStates;
using Robust.Server.Physics3D;
using Robust.Shared.GameObjects;

static class SectionScenarios
{
    internal static void Run(Action<bool,string> check)
    {
        var queue = new InitialStateQueue<object>();
        var players = Enumerable.Range(0,8).Select(_ => new object()).ToArray();
        var live = new Dictionary<object,int> { [players[0]] = 0 };
        var first = queue.Select(players.AsSpan(0,6), live, 2);
        check(first.SequenceEqual(players.AsSpan(0,3)) && queue.Count == 3, "admit only new sessions against join budget");
        live.Add(players[1],1);
        live.Add(players[2],2);
        var next = queue.Select([players[7],players[6],players[5],players[4],players[1],players[0]], live, 1);
        check(next.Length == 3 && next[^1] == players[4] && queue.Count == 3,
            "drop disconnected waiter and preserve FIFO across reordering");
        check(queue.Select(players,live,0).Length == 8 && queue.Count == 0, "disable live join limit");

        using var left = new PhysicsWorld3D(Vector3.Zero);
        using var right = new PhysicsWorld3D(Vector3.Zero);
        var firstDeck = left.CreateDeckTerrain(new EntityUid(91));
        var secondDeck = right.CreateDeckTerrain(new EntityUid(92));
        var random = new Random(9001);
        var a = new UpperHull();
        var b = new UpperHull();
        for (var i = 0; i < 128; i++)
        {
            foreach (var terrain in new[] { firstDeck, secondDeck })
                terrain.Set(new DeckCell(random.Next(-52,53), random.Next(-52,53), random.Next(1,5),
                    random.Next(2) == 1 ? DeckTile.Wall : DeckTile.Floor));
        }
        firstDeck.Flush();
        secondDeck.Flush();
        a.Rebuild(firstDeck);
        b.Rebuild(secondDeck);
        float Pick(float range) => range * (2 * random.NextSingle() - 1);
        UpperHull.Pose Pose()
        {
            var pos = new Vector2(Pick(50),Pick(50));
            return new(pos,Pick(3.14f),new Vector2(Pick(120),Pick(120)),Pick(3),pos+new Vector2(Pick(5),Pick(5)));
        }
        var cases = Enumerable.Range(0,256).Select(_ => (A:Pose(),B:Pose(),Step:random.NextSingle()*.1f)).ToArray();
        var hits = 0;
        foreach (var (pa,pb,dt) in cases)
        {
            var expected = UpperHull.Query(a,pa,b,pb,dt,false,out var all);
            var actual = UpperHull.Contact(a,pa,b,pb,dt,out var filtered);
            if (expected != actual || all != filtered)
                throw new Exception($"section mismatch {pa} {pb} {dt} {all} {filtered}");
            if (actual) hits++;
        }
        check(hits > 0 && hits < cases.Length, $"256 swept hull comparisons including {hits} contacts");
        if (Environment.GetEnvironmentVariable("P_TEST_HULL_NATIVE") == "1")
            check(ServerBatch.Native && UpperHull.NativePairBatches > 0, "Rust section pairs active");
        foreach (var filter in new[] {false,true})
        {
            var start = Stopwatch.GetTimestamp();
            var allocated = GC.GetAllocatedBytesForCurrentThread();
            var count = 0;
            foreach (var (pa,pb,dt) in cases)
                if (UpperHull.Query(a,pa,b,pb,dt,filter,out _)) count++;
            var bytes = GC.GetAllocatedBytesForCurrentThread() - allocated;
            Console.WriteLine(FormattableString.Invariant($"HULL filtered={filter} ms={Stopwatch.GetElapsedTime(start).TotalMilliseconds:F3} hits={count} allocated={bytes}"));
        }
    }
}
