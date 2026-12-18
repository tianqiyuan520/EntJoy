using System.Globalization;
using EntJoy.ECS;

namespace EntJoySample.NativeText
{
    public struct DamageLabel : IComponentData
    {
        public StringId Name;
        public int Amount;
        public FixedString64 Rendered;
    }

    internal static class NativeTextSample
    {
        public static void Run()
        {
            using var world = new World("Native text");
            StringId name = world.Strings.Intern("伤害");
            int amount = 1234;

            // 显示层拼文本：ECS 只存 StringId 和数值；千分位、百分比等格式化留在展示层。
            string display = $"{world.Strings.Resolve(name)} {amount.ToString("N0", CultureInfo.InvariantCulture)}";
            var rendered = default(FixedString64);
            if (!rendered.TrySet(display))
                throw new InvalidOperationException("Damage text exceeds FixedString64 capacity.");

            var em = world.EntityManager;
            Entity entity = em.NewEntity(typeof(DamageLabel));
            em.Set(entity, new DamageLabel { Name = name, Amount = amount, Rendered = rendered });

            var snapshot = world.TakeSnapshot();
            world.Strings.Intern("快照之后新增");
            world.Restore(snapshot);

            DamageLabel restored = em.GetComponent<DamageLabel>(entity);
            string shown = $"{world.Strings.Resolve(restored.Name)} {restored.Amount.ToString("N0", CultureInfo.InvariantCulture)}";
            if (restored.Name != name || restored.Amount != amount || restored.Rendered.ToString() != display
                || shown != "伤害 1,234" || world.Strings.Count != 1)
                throw new InvalidOperationException("Native text display or snapshot restore failed.");

            Console.WriteLine($"Display: {shown}");
            Console.WriteLine($"FixedString64: {restored.Rendered} bytes={restored.Rendered.Length} StringTableEntries={world.Strings.Count}");
        }
    }
}
