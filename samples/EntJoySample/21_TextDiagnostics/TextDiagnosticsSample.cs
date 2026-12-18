using System;
using System.Text.Json;
using EntJoy.ECS;

namespace EntJoySample.TextDiagnostics
{
    public struct NamedDamage : IComponentData
    {
        public StringId Name;
        public FixedString64 Tag;
        public FixedString128 Description;
        public int Amount;
    }

    internal static class TextDiagnosticsSample
    {
        public static void Run()
        {
            using var world = new World("Text diagnostics");
            var em = world.EntityManager;
            StringId name = world.Strings.Intern("伤害");
            Entity entity = em.NewEntity(typeof(NamedDamage));
            em.Set(entity, new NamedDamage
            {
                Name = name,
                Tag = FixedString64.From("IronGuard"),
                Description = FixedString128.From("守卫北境的三级重装单位"),
                Amount = 1234,
            });

            using (JsonDocument document = JsonDocument.Parse(em.ExportDebugJson()))
            {
                JsonElement fields = document.RootElement.GetProperty("entities")[0]
                    .GetProperty("components")[0].GetProperty("fields");
                if (fields.GetProperty("Name").GetString() != "伤害"
                    || fields.GetProperty("Tag").GetString() != "IronGuard"
                    || fields.GetProperty("Description").GetString() != "守卫北境的三级重装单位"
                    || fields.GetProperty("Amount").GetInt32() != 1234)
                {
                    throw new InvalidOperationException("Debug JSON did not expose the text and numeric fields.");
                }
                Console.WriteLine($"JSON: Name={fields.GetProperty("Name").GetString()} Tag={fields.GetProperty("Tag").GetString()} Amount={fields.GetProperty("Amount").GetInt32()}");
            }

            string dump = em.DumpEntity(entity);
            if (!dump.Contains("Name=伤害") || !dump.Contains("Description=守卫北境的三级重装单位")
                || !dump.Contains("Amount=1234"))
            {
                throw new InvalidOperationException("DumpEntity did not resolve the text fields.");
            }
            Console.WriteLine("Dump: " + dump.Split('\n')[1].Trim());

            EntityQuery query = world.GetOrCreateEntityQuery(new QueryBuilder().WithAll<NamedDamage>());
            if (CountName(world, query, name) != 1) throw new InvalidOperationException("Text query failed.");
            long before = GC.GetAllocatedBytesForCurrentThread();
            int matches = 0;
            for (int pass = 0; pass < 8; pass++) matches += CountName(world, query, name);
            long allocated = GC.GetAllocatedBytesForCurrentThread() - before;
            if (matches != 8 || allocated != 0)
                throw new InvalidOperationException($"Text query allocated {allocated} managed bytes or returned {matches} matches.");
            Console.WriteLine($"Query: matches={matches} allocatedBytes={allocated}");
        }

        private static int CountName(World world, EntityQuery query, StringId name)
        {
            int count = 0;
            foreach (var chunk in world.QueryChunks<NamedDamage>(query))
            {
                var values = chunk.ReadOnlySpan<NamedDamage>();
                for (int i = 0; i < values.Length; i++)
                    if (values[i].Name == name) count++;
            }
            return count;
        }
    }
}
