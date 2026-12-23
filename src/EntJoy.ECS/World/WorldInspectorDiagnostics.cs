using System;
using System.Collections.Generic;
using System.IO;
using System.Text.Json;
using EntJoy.JobSystem;

namespace EntJoy.ECS
{
    internal static class WorldInspectorDiagnostics
    {
        internal static readonly byte[] EmptySchedule = JsonSerializer.SerializeToUtf8Bytes(new
        {
            systemCount = 0,
            layerCount = 0,
            serialWithinLayer = true,
            layers = Array.Empty<object>(),
        });

        internal static byte[] BuildSchedule(List<List<SystemSlot>> layers)
        {
            using var stream = new MemoryStream();
            using (var json = new Utf8JsonWriter(stream))
            {
                json.WriteStartObject();
                int count = 0;
                for (int i = 0; i < layers.Count; i++) count += layers[i].Count;
                json.WriteNumber("systemCount", count);
                json.WriteNumber("layerCount", layers.Count);
                json.WriteBoolean("serialWithinLayer", true);
                json.WriteStartArray("layers");
                for (int i = 0; i < layers.Count; i++)
                {
                    json.WriteStartObject();
                    json.WriteNumber("index", i);
                    json.WriteStartArray("systems");
                    foreach (SystemSlot slot in layers[i])
                    {
                        json.WriteStartObject();
                        json.WriteString("name", slot.Name);
                        json.WriteString("type", slot.SystemType?.FullName);
                        json.WriteNumber("order", slot.Order);
                        WriteTypes(json, "reads", slot.ReadComponents);
                        WriteTypes(json, "writes", slot.WriteComponents);
                        WriteTypes(json, "orderBefore", slot.OrderBefore);
                        WriteTypes(json, "orderAfter", slot.OrderAfter);
                        json.WriteEndObject();
                    }
                    json.WriteEndArray();
                    json.WriteEndObject();
                }
                json.WriteEndArray();
                json.WriteEndObject();
            }
            return stream.ToArray();
        }

        private static void WriteTypes(Utf8JsonWriter json, string property, IEnumerable<Type>? types)
        {
            json.WriteStartArray(property);
            if (types != null)
            {
                foreach (Type type in types) json.WriteStringValue(type.FullName ?? type.Name);
            }
            json.WriteEndArray();
        }

        internal static byte[] BuildTimeline(ReadOnlySpan<ProfilerEntry> entries)
        {
            ulong origin = ulong.MaxValue;
            for (int i = 0; i < entries.Length; i++)
                if (entries[i].StartCycles < origin) origin = entries[i].StartCycles;
            double ticksToMs = 1000.0 / System.Diagnostics.Stopwatch.Frequency;
            using var stream = new MemoryStream();
            using (var json = new Utf8JsonWriter(stream))
            {
                json.WriteStartObject();
                json.WriteBoolean("enabled", JobProfiler.Enabled);
                json.WriteNumber("sampleCount", entries.Length);
                json.WriteStartArray("jobs");
                for (int i = 0; i < entries.Length; i++)
                {
                    ProfilerEntry entry = entries[i];
                    json.WriteStartObject();
                    json.WriteString("name", JobProfiler.GetJobName(entry.JobNameHash));
                    json.WriteNumber("startMs", entry.StartCycles >= origin ? (entry.StartCycles - origin) * ticksToMs : 0);
                    json.WriteNumber("durationMs", entry.EndCycles >= entry.StartCycles
                        ? (entry.EndCycles - entry.StartCycles) * ticksToMs : 0);
                    json.WriteNumber("thread", entry.ThreadIndex);
                    json.WriteString("kind", entry.JobType switch
                    {
                        0 => "IJob", 1 => "IJobFor", 2 => "IJobParallelFor", 3 => "IJobParallelForBatch",
                        _ => $"type-{entry.JobType}",
                    });
                    json.WriteEndObject();
                }
                json.WriteEndArray();
                json.WriteEndObject();
            }
            return stream.ToArray();
        }
    }
}
