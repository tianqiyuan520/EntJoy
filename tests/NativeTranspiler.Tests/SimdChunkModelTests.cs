using System.Collections.Generic;
using System.Linq;
using Microsoft.CodeAnalysis;
using Microsoft.CodeAnalysis.CSharp.Syntax;
using NativeTranspiler.Analyzer;
using Xunit;

namespace NativeTranspiler.Tests;

public class SimdChunkModelTests
{
    private const string Header = @"using EntJoy.Collections;
using EntJoy.ECS;
public struct ChunkProbeValue { public int Id; public float Value; }
public struct ChunkProbeJob {
";

    private const string ReadWriteBody = @"
        for (int i = 0; i < values.Length; i++)
        {
            var value = values[i];
            value.Value += 1;
            var snapshot = values[i].Value;
            values[i] = value;
        }";

    private static (Compilation compilation, MethodDeclarationSyntax method, ForStatementSyntax loop, SemanticModel model)
        Parse(string body)
    {
        var source = Header + @"
    public void Execute(ArchetypeChunk chunk, in ChunkEnabledMask mask) {
        var values = chunk.GetComponentDataNativeArray<ChunkProbeValue>();
        " + body + @"
    }
}";
        var compilation = GeneratorHarness.CreateCompilation(source, out _);
        var tree = compilation.SyntaxTrees.Single(t => t.FilePath.EndsWith("UserCode.cs"));
        var method = tree.GetRoot().DescendantNodes().OfType<MethodDeclarationSyntax>().Single();
        var loop = method.DescendantNodes().OfType<ForStatementSyntax>().Single();
        return (compilation, method, loop, compilation.GetSemanticModel(tree));
    }

    private static SimdChunkModel Analyze(string body)
    {
        var (_, method, loop, semanticModel) = Parse(body);
        var model = SimdChunkModel.TryAnalyze(method, loop, semanticModel,
            new List<(string name, string elemType, int compIndex)> { ("values", "ChunkProbeValue", 0) });
        Assert.NotNull(model);
        return model;
    }

    private static SimdChunkModel? TryAnalyze(string body)
    {
        var (_, method, loop, semanticModel) = Parse(body);
        return SimdChunkModel.TryAnalyze(method, loop, semanticModel,
            new List<(string name, string elemType, int compIndex)> { ("values", "ChunkProbeValue", 0) });
    }

    [Fact]
    public void RecordsColumnIdentity()
    {
        var column = Assert.Single(Analyze(ReadWriteBody).Columns);
        Assert.Equal("values", column.Name);
        Assert.Equal("ChunkProbeValue", column.CppElementType);
        Assert.Equal(0, column.ComponentIndex);
    }

    [Fact]
    public void RecordsReadWriteAndFieldPath()
    {
        var accesses = Analyze(ReadWriteBody).Accesses;
        Assert.Contains(accesses, access => access.IsRead && !access.IsWritten);
        Assert.Contains(accesses, access => access.IsWritten && !access.IsRead);
        Assert.Contains(accesses, access =>
            access.IsRead && access.Fields.Count == 1 && access.Fields[0].Name == "Value");
    }

    [Fact]
    public void RecordsCopySourceMutationAndWriteBack()
    {
        var model = Analyze(ReadWriteBody);
        var column = Assert.Single(model.Columns);
        var copy = Assert.Single(model.Copies);
        Assert.Equal("value", copy.Local.Name);
        Assert.Same(column, copy.Source);
        Assert.True(copy.Mutated);
        Assert.True(copy.HasWriteBack);
        Assert.True(copy.IsDirectLoopBodyDeclaration);
        Assert.False(copy.HasWholeValueUse);
        Assert.True(copy.HasFieldUse);
        Assert.True(model.CanDecomposeCopies);
    }

    [Fact]
    public void RejectsIndexDependency()
    {
        Assert.Null(TryAnalyze(@"
        for (int i = 1; i < values.Length; i++) values[i] = values[i - 1];"));
    }

    [Fact]
    public void RecordsChunkScopedReturnForPrefixTermination()
    {
        Assert.NotNull(TryAnalyze(@"
        for (int i = 0; i < values.Length; i++)
        {
            var value = values[i];
            if (value.Id < 0) return;
            values[i] = value;
        }"));
    }

    [Fact]
    public void RecordsFieldlessAliasWriteBackAsDecomposableWholeStruct()
    {
        var model = Analyze(@"
        for (int i = 0; i < values.Length; i++)
        {
            var value = values[i];
            var copy = value;
            values[i] = copy;
        }");

        Assert.Equal(2, model.Copies.Count);
        Assert.All(model.Copies, copy => Assert.False(copy.HasFieldUse));
        Assert.True(model.CanDecomposeCopies);
    }

    [Fact]
    public void RejectsMutatedCounterAliasAsIndexOfUnknownDependency()
    {
        Assert.Null(TryAnalyze(@"
        for (int i = 0; i < values.Length; i++)
        {
            int index = i;
            index++;
            values[index].Value += 1;
        }"));
    }

    [Fact]
    public void RecordsShortenedEntityLoopExclusiveEndOffset()
    {
        var model = Analyze(@"
        for (int i = 0; i < values.Length - 1; i++)
            values[i].Value += 1;");

        Assert.Equal(-1, model.EntityExclusiveEndOffset);
        Assert.All(model.Accesses, access => Assert.Equal(0, access.IndexOffset));
    }

    [Fact]
    public void RecordsNonzeroEntityStart()
    {
        var model = Analyze(@"
        for (int seed = 1; seed < values.Length; seed++)
            values[seed].Value += 1;");

        Assert.Equal(1, model.EntityStart);
        Assert.Equal(0, model.EntityExclusiveEndOffset);
    }

    [Fact]
    public void AcceptsCopyInsidePlainNestedBlock()
    {
        var model = Analyze(@"
        for (int i = 0; i < values.Length; i++)
        {
            {
                var value = values[i];
                value.Value += 1;
                values[i] = value;
            }
        }");

        var copy = Assert.Single(model.Copies);
        Assert.True(copy.IsDirectLoopBodyDeclaration);
        Assert.False(copy.HasWholeValueUse);
        Assert.True(model.CanDecomposeCopies);
    }

    [Fact]
    public void WholeCopyWriteBackWithoutFieldReadIsDecomposableThroughWholeStruct()
    {
        var model = Analyze(@"
        for (int i = 0; i < values.Length; i++)
        {
            var value = values[i];
            values[i] = value;
        }");

        var copy = Assert.Single(model.Copies);
        Assert.False(copy.HasFieldUse);
        Assert.True(model.CanDecomposeCopies);
    }

    [Fact]
    public void ValueProducingIncrementIsLeftToEmitterCapability()
    {
        var model = Analyze(@"
        for (int i = 0; i < values.Length; i++)
        {
            var value = values[i];
            int previous = value.Value++;
            values[i] = value;
        }");

        Assert.NotNull(model);
    }

    [Fact]
    public void MutableRootWithWriteBackAliasIsDecomposableThroughWholeStruct()
    {
        var model = Analyze(@"
        for (int i = 0; i < values.Length; i++)
        {
            var value = values[i];
            var snapshot = value;
            value.Value += 1;
            values[i] = snapshot;
            values[i] = value;
        }");

        Assert.NotNull(model);
        Assert.True(model.CanDecomposeCopies);
        Assert.Equal(2, model.Copies.Count);
    }

    [Fact]
    public void MultiFieldComponentWithMutatedIndexAndSecondCopyIsDecomposable()
    {
        var model = Analyze(@"
        for (int i = 0; i < values.Length; i++)
        {
            int index = i;
            var value = values[index];
            value.Value += 1;
            values[index] = value;
            index++;
            var second = values[index - 1];
            second.Value += value.Value;
            values[index - 1] = second;
        }");

        Assert.True(model.CanDecomposeCopies);
    }
}
