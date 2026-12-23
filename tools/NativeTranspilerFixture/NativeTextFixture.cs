using EntJoy.Collections;
using EntJoy.ECS;
using EntJoy.JobSystem;
using NativeTranspiler;

namespace NativeTranspilerFixture;

public struct NativeTextLabel : IComponentData
{
    public StringId Title;
    public FixedString64 Name;
    public FixedString128 Description;
}

[NativeTranspile(Target = BackendTarget.Cpp)]
public struct NativeTextReadJob : IJobEntity
{
    public NativeArray<int> Output;
    public int ExpectedTitle;

    public void Execute(in NativeTextLabel label)
    {
        Output[0] = label.Title.Value == ExpectedTitle ? 1 : 0;
        Output[1] = label.Name.Length;
        Output[2] = (int)label.Name.Word0;
        Output[3] = label.Description.Length;
        Output[4] = (int)label.Description.Word15;
    }
}

#if ENTJOY_FIXTURE_ISPC
public struct NativeTextResult : IComponentData
{
    public int Matched;
    public int NameLength;
    public int NameWord0;
    public int DescriptionLength;
    public int DescriptionWord15;
}

[NativeTranspile(Target = BackendTarget.Ispc)]
public struct NativeTextReadIspcJob : IJobEntity
{
    public int ExpectedTitle;

    public void Execute(in NativeTextLabel label, ref NativeTextResult result)
    {
        result.Matched = label.Title.Value == ExpectedTitle ? 1 : 0;
        result.NameLength = label.Name.Length;
        result.NameWord0 = (int)label.Name.Word0;
        result.DescriptionLength = label.Description.Length;
        result.DescriptionWord15 = (int)label.Description.Word15;
    }
}
#endif

internal static class NativeTextFixture
{
    internal static void Run()
    {
        using var world = new World("NativeTextFixture");
        var em = world.EntityManager;
        StringId title = world.Strings.GetOrAdd("铁卫");
        var label = new NativeTextLabel
        {
            Title = title,
            Name = FixedString64.From("IronGuard"),
            Description = FixedString128.From(new string('z', 128)),
        };
        Entity entity = em.NewEntity(typeof(NativeTextLabel));
        em.Set(entity, label);
        var query = new QueryBuilder().WithAll<NativeTextLabel>();
        var output = new NativeArray<int>(5, Allocator.Persistent);
        var job = new NativeTextReadJob { Output = output, ExpectedTitle = title.Value };

        try
        {
            job.Run(query, world);
            Check("Run", label, output);
            for (int i = 0; i < output.Length; i++) output[i] = 0;
            job.Schedule(query, world).Complete();
            Check("Schedule", label, output);
#if ENTJOY_FIXTURE_ISPC
            Entity resultEntity = em.NewEntity(typeof(NativeTextLabel), typeof(NativeTextResult));
            em.Set(resultEntity, label);
            var ispcQuery = new QueryBuilder().WithAll<NativeTextLabel, NativeTextResult>();
            var ispcJob = new NativeTextReadIspcJob { ExpectedTitle = title.Value };
            ispcJob.Run(ispcQuery, world);
            CheckIspc("ISPC Run", label, em.GetComponent<NativeTextResult>(resultEntity));
            em.Set(resultEntity, default(NativeTextResult));
            ispcJob.Schedule(ispcQuery, world).Complete();
            CheckIspc("ISPC Schedule", label, em.GetComponent<NativeTextResult>(resultEntity));
#endif
            Console.WriteLine("PASS: native IJobEntity reads StringId and FixedString64/128 fields");
        }
        finally
        {
            output.Dispose();
        }
    }

    private static void Check(string operation, in NativeTextLabel label, NativeArray<int> output)
    {
        if (output[0] != 1 || output[1] != label.Name.Length || output[2] != (int)label.Name.Word0
            || output[3] != label.Description.Length || output[4] != (int)label.Description.Word15)
        {
            throw new InvalidOperationException(
                $"{operation}: native text fields mismatch: {output[0]},{output[1]},{output[2]},{output[3]},{output[4]}");
        }
    }

#if ENTJOY_FIXTURE_ISPC
    private static void CheckIspc(string operation, in NativeTextLabel label, in NativeTextResult result)
    {
        if (result.Matched != 1 || result.NameLength != label.Name.Length || result.NameWord0 != (int)label.Name.Word0
            || result.DescriptionLength != label.Description.Length || result.DescriptionWord15 != (int)label.Description.Word15)
        {
            throw new InvalidOperationException($"{operation}: ISPC text fields mismatch.");
        }
    }
#endif
}
