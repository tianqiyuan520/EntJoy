using System;
using System.IO;
using System.Linq;
using System.Runtime.CompilerServices;
using Xunit;

namespace NativeTranspiler.Tests
{
    public class NativeTranspilerArchitectureTests
    {
        [Fact]
        public void AnalyzerSourcesStayInFeatureDirectories()
        {
            string root = Path.GetFullPath(Path.Combine(Path.GetDirectoryName(ThisFile())!,
                "..", "..", "src", "NativeTranspiler", "Analyzer"));
            Assert.Equal(new[]
            {
                "CmakeGenerator.cs",
                "NativeTranspilerContext.cs",
                "NativeTranspilerGenerator.Emission.cs",
                "NativeTranspilerGenerator.NativeBuild.cs",
                "NativeTranspilerGenerator.Orchestration.cs",
                "NativeTranspilerGenerator.Symbols.cs",
                "NativeTranspilerGenerator.cs"
            }, Files(root, "Generation"));
            Assert.Equal(new[]
            {
                "StatementTranslator.Expressions.cs",
                "StatementTranslator.Math.cs",
                "StatementTranslator.Statements.cs",
                "StatementTranslator.cs"
            }, Files(root, "Ast"));
            Assert.Equal(new[]
            {
                "CppBatchStatementTranslator.cs",
                "CppChunkStatementTranslator.Aliases.cs",
                "CppChunkStatementTranslator.cs",
                "CppEntityStatementTranslator.cs",
                "CppGenerator.cs",
                "CppPointerStatementTranslator.Expressions.cs",
                "CppPointerStatementTranslator.Patterns.cs",
                "CppPointerStatementTranslator.cs",
                "CppStaticSumGenerator.cs"
            }, Files(root, "Cpp"));
            Assert.Equal(new[]
            {
                "BindingsGenerator.Delegates.cs",
                "BindingsGenerator.Fields.cs",
                "BindingsGenerator.Interop.cs",
                "BindingsGenerator.Schedule.cs",
                "BindingsGenerator.cs",
                "BindingsNames.cs"
            }, Files(root, "Common/Bindings"));
            Assert.Equal(new[]
            {
                "JobIntentChecker.cs",
                "NativeTranspileValidator.Calls.cs",
                "NativeTranspileValidator.Descriptors.cs",
                "NativeTranspileValidator.Job.cs",
                "NativeTranspileValidator.Method.cs",
                "NativeTranspileValidator.cs"
            }, Files(root, "Common/Validation"));
            Assert.Equal(new[]
            {
                "AutoSimdProvenance.cs",
                "SimdBatchDependencies.cs",
                "SimdGuardEmitter.cs",
                "SimdIndexExpression.cs",
                "SimdIntegerDivisionSafety.cs",
                "SimdLoopModel.cs",
                "SimdMathCapabilities.cs",
                "SimdSourceFacts.cs",
                "SimdStagedLoopWriteCollector.cs",
                "SimdStorageFacts.cs"
            }, Files(root, "Common/SimdSupport"));
            Assert.Equal(new[]
            {
                "AttributeHelper.cs",
                "Config.cs",
                "DataParallelLoop.cs",
                "IntForLoop.cs",
                "JobFacts.cs",
                "NativeApiSurface.cs",
                "NativeArrayViewAccess.cs",
                "NativeTranspiler.cs",
                "RuntimeApi.cs",
                "SymbolHelper.cs",
            }, Files(root, "Common"));
            Assert.Equal(new[]
            {
                "CodeGenIo.cs",
                "CodeIndent.cs",
                "CodeWriter.cs",
                "SourceSyntax.cs",
                "TextScan.cs",
                "UnsupportedMarkers.cs"
            }, Files(root, "Common/Codegen"));
            Assert.Equal(new[]
            {
                "CppIntegerSemantics.cs",
                "CppNumericLiteral.cs",
                "NumericSettings.cs",
                "SystemMathCall.cs"
            }, Files(root, "Common/Numeric"));
            Assert.Equal(new[]
            {
                "CppJobAbi.cs",
                "CppJobGenerator.Adapters.cs",
                "CppJobGenerator.AutoSimdBatch.cs",
                "CppJobGenerator.ChunkAdapters.cs",
                "CppJobGenerator.ChunkSimd.Rewriters.cs",
                "CppJobGenerator.ChunkSimd.cs",
                "CppJobGenerator.Entries.cs",
                "CppJobGenerator.Fields.cs",
                "CppJobGenerator.MathGuards.cs",
                "CppJobGenerator.RangeAdapters.cs",
                "CppJobGenerator.Types.cs",
                "CppJobGenerator.cs",
                "CppJobNames.cs"
            }, Files(root, "Cpp/Jobs"));
            Assert.Equal(new[]
            {
                "IspcGenerator.Arguments.cs",
                "IspcGenerator.Chunk.cs",
                "IspcGenerator.Containers.cs",
                "IspcGenerator.Helper.cs",
                "IspcGenerator.Jobs.cs",
                "IspcGenerator.Method.cs",
                "IspcGenerator.cs"
            }, Files(root, "Ispc/Generator"));
            Assert.Equal(new[]
            {
                "IspcChunkStatementTranslator.cs",
                "IspcStatementTranslator.Calls.cs",
                "IspcStatementTranslator.ControlFlow.cs",
                "IspcStatementTranslator.Events.cs",
                "IspcStatementTranslator.Expressions.cs",
                "IspcStatementTranslator.Uniformity.cs",
                "IspcStatementTranslator.cs"
            }, Files(root, "Ispc/Statements"));
            Assert.Equal(new[]
            {
                "IspcCommonSource.cs",
                "IspcTypeMapper.cs"
            }, Files(root, "Ispc"));
            Assert.Equal(new[]
            {
                "SimdControlFlowGenerator.Branches.cs",
                "SimdControlFlowGenerator.Calls.cs",
                "SimdControlFlowGenerator.Expressions.cs",
                "SimdControlFlowGenerator.Indices.cs",
                "SimdControlFlowGenerator.Locals.cs",
                "SimdControlFlowGenerator.Memory.cs",
                "SimdControlFlowGenerator.Operators.cs",
                "SimdControlFlowGenerator.Stores.cs",
                "SimdControlFlowGenerator.Switch.cs",
                "SimdControlFlowGenerator.SwitchExpression.cs",
                "SimdControlFlowGenerator.VaryingSwitch.cs",
                "SimdControlFlowGenerator.cs"
            }, Files(root, "Simd/ControlFlow"));
            Assert.Equal(new[]
            {
                "SimdStraightLineBindingRules.cs",
                "SimdStraightLineMathRules.cs",
                "SimdStraightLineTypeRules.cs"
            }, Files(root, "Simd/StraightLine/Rules"));
            Assert.Equal(new[]
            {
                "SimdStraightLineCppPrinter.cs",
                "SimdStraightLineOuterGenerator.cs",
                "SimdStraightLineStaticLoopGenerator.cs"
            }, Files(root, "Simd/StraightLine/Generation"));
            Assert.Equal(new[]
            {
                "SimdStraightLine.Expressions.cs",
                "SimdStraightLine.Loops.cs",
                "SimdStraightLine.Statements.cs",
                "SimdStraightLine.cs",
                "SimdStraightLineDependencies.cs",
                "SimdStraightLineNodes.cs",
                "SimdStraightLinePipeline.cs",
                "SimdStraightLineType.cs",
                "SimdStraightLineValidator.cs"
            }, Files(root, "Simd/StraightLine"));
            Assert.Equal(new[]
            {
                "SimdChunkModel.Analysis.cs",
                "SimdChunkModel.cs",
                "SimdLoopGenerator.cs",
                "SimdLoopReduction.cs",
                "SimdMask.cs",
                "SimdVariableAnalyzer.cs",
                "SimdVectorTypes.cs",
                "SimdVectorizability.cs"
            }, Files(root, "Simd"));
            Assert.Empty(Directory.EnumerateFiles(root, "*.cs", SearchOption.TopDirectoryOnly));
        }

        private static string[] Files(string root, string relativeDirectory)
        {
            string directory = Path.Combine(root, relativeDirectory.Replace('/', Path.DirectorySeparatorChar));
            return Directory.EnumerateFiles(directory, "*.cs", SearchOption.TopDirectoryOnly)
                .Select(path => Path.GetFileName(path)!)
                .OrderBy(name => name, StringComparer.Ordinal)
                .ToArray();
        }

        private static string ThisFile([CallerFilePath] string path = "") => path;
    }
}
