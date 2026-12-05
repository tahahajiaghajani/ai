using System.Security.Cryptography;
using System.Text;
using Raval.App.Install;

namespace Raval.Tests.Packaging;

public class ModelsTests
{
    private const string Documented = """
        {
          "models": [
            { "name": "qwen3-4b-instruct-2507", "file": "Qwen3-4B-Instruct-2507-Q4_K_M.gguf", "role": "chat", "sha256": "aa",
              "sizeBytes": 2497281120, "contextLength": 262144, "license": "Apache-2.0", "active": true, "gpuLayers": 99 },
            { "name": "qwen3-1.7b", "file": "Qwen3-1.7B-Q4_K_M.gguf", "role": "chat", "sizeBytes": 1107409472, "contextLength": 40960, "license": "Apache-2.0", "active": false },
            { "name": "bge-m3", "file": "bge-m3-Q8_0.gguf", "role": "embedding", "sizeBytes": 634553760, "contextLength": 8192, "license": "MIT", "active": true }
          ],
          "schema": 1
        }
        """;

    [Fact]
    public void The_manifest_format_round_trips_with_extra_keys()
    {
        var m = ModelsManifest.Parse(Documented);
        Assert.Equal(3, m.Models.Count);
        Assert.Equal("embed", m.Models[2].Role); // "embedding" is understood
        Assert.Equal(262144, m.Models[0].ContextLength);
        var json = m.ToJson();
        Assert.Contains("\"gpuLayers\": 99", json);
        Assert.Contains("\"schema\": 1", json);
        Assert.Contains("\"sizeBytes\": 2497281120", json);
        Assert.Contains("\"active\": true", json);
        var back = ModelsManifest.Parse(json);
        Assert.Equal(m.Models.Select(x => (x.Name, x.File, x.Role, x.Active)), back.Models.Select(x => (x.Name, x.File, x.Role, x.Active)));
    }

    [Fact]
    public void The_runtime_registry_spellings_are_read_and_kept()
    {
        // the AI runtime's registry (Modules/Ai/Runtime/ModelRegistry) saves the same file: "size", "trainCtx", "licence"
        var m = ModelsManifest.Parse("""
            { "models": [ { "name": "qwen3-1.7b", "file": "Qwen3-1.7B-Q4_K_M.gguf", "role": "chat", "size": 1107409472, "trainCtx": 40960,
                            "licence": "Apache-2.0", "tier": "lite", "status": "ok", "active": true } ] }
            """);
        var e = Assert.Single(m.Models);
        Assert.Equal(1107409472, e.SizeBytes);
        Assert.Equal(40960, e.ContextLength);
        Assert.Equal("Apache-2.0", e.License);
        var json = m.ToJson();
        Assert.Contains("\"trainCtx\": 40960", json);
        Assert.Contains("\"tier\": \"lite\"", json);
        Assert.Equal(1107409472, Assert.Single(ModelsManifest.Parse(json).Models).SizeBytes);
    }

    [Fact]
    public void Upsert_updates_by_file_and_keeps_activation()
    {
        var m = ModelsManifest.Parse(Documented);
        var e = m.Upsert(new ModelEntry { Name = "qwen3-4b", File = "qwen3-4b-instruct-2507-q4_k_m.gguf", Role = "chat", Sha256 = "bb", SizeBytes = 1 });
        Assert.Equal(3, m.Models.Count);
        Assert.True(e.Active);
        Assert.Equal("bb", e.Sha256);
        Assert.NotNull(e.Extra);
        var added = m.Upsert(new ModelEntry { Name = "bge-m3", File = "bge-m3-F16.gguf", Role = "embed", Active = true });
        Assert.Equal(4, m.Models.Count);
        Assert.NotEqual("bge-m3", added.Name); // names stay unique
        Assert.Single(m.Models, x => x.Role == "embed" && x.Active);
        Assert.True(added.Active);
    }

    [Fact]
    public void Activation_is_one_per_role()
    {
        var m = ModelsManifest.Parse(Documented);
        m.Activate(m.Models[1]);
        Assert.False(m.Models[0].Active);
        Assert.True(m.Models[1].Active);
        Assert.True(m.Models[2].Active);
    }

    [Fact]
    public void Laptops_get_the_small_model_and_servers_the_large_one()
    {
        ModelsManifest Fresh()
        {
            var m = ModelsManifest.Parse(Documented);
            foreach (var x in m.Models) x.Active = false;
            return m;
        }
        var laptop = Fresh();
        laptop.EnsureActive("lite", 16 * 1024, _ => true);
        Assert.Equal("qwen3-1.7b", laptop.Models.Single(x => x.Role == "chat" && x.Active).Name);
        var server = Fresh();
        server.EnsureActive("standard", 32 * 1024, _ => true);
        Assert.Equal("qwen3-4b-instruct-2507", server.Models.Single(x => x.Role == "chat" && x.Active).Name);
        Assert.Equal("bge-m3", server.Models.Single(x => x.Role == "embed" && x.Active).Name);
        // a small server: the 4B model would take more than its share of 4 GB
        var small = Fresh();
        small.EnsureActive("standard", 4 * 1024, _ => true);
        Assert.Equal("qwen3-1.7b", small.Models.Single(x => x.Role == "chat" && x.Active).Name);
        // an administrator's choice is never changed, and missing files are never activated
        var chosen = ModelsManifest.Parse(Documented);
        chosen.EnsureActive("lite", 8 * 1024, _ => true);
        Assert.True(chosen.Models[0].Active);
        var missing = Fresh();
        missing.EnsureActive("lite", 8 * 1024, x => x.Role != "chat");
        Assert.DoesNotContain(missing.Models, x => x.Role == "chat" && x.Active);
    }

    [Theory]
    [InlineData("chat", "chat")]
    [InlineData("ChatLarge", "chatLarge")]
    [InlineData("embeddings", "embed")]
    [InlineData("reranker", "rerank")]
    public void Roles_are_normalised(string given, string expected) => Assert.Equal(expected, ModelsManifest.NormalizeRole(given));

    [Fact]
    public void Unknown_roles_are_refused() => Assert.Throws<UsageException>(() => ModelsManifest.NormalizeRole("vision"));

    [Fact]
    public void Roles_are_inferred_from_names_and_metadata()
    {
        Assert.Equal("rerank", ModelsManifest.InferRole("bge-reranker-v2-m3-Q8_0.gguf", null));
        Assert.Equal("embed", ModelsManifest.InferRole("bge-m3-Q8_0.gguf", null));
        Assert.Equal("embed", ModelsManifest.InferRole("model.gguf", Info("bert", pooling: null)));
        Assert.Equal("rerank", ModelsManifest.InferRole("model.gguf", Info("bert", pooling: 4)));
        Assert.Equal("embed", ModelsManifest.InferRole("Qwen3-Embedding-0.6B.gguf", Info("qwen3", pooling: 3)));
        Assert.Equal("chat", ModelsManifest.InferRole("Qwen3-4B-Instruct-2507-Q4_K_M.gguf", Info("qwen3", pooling: null)));
        Assert.Equal("qwen3-1.7b-q4_k_m", ModelsManifest.NameFromFile("Qwen3-1.7B-Q4_K_M.gguf"));
    }

    private static GgufInfo Info(string arch, int? pooling) => new(3, 1, arch, null, null, null, pooling, new Dictionary<string, object?>());

    /// <summary>A GGUF header as llama.cpp writes it (little-endian, version 3).</summary>
    private static byte[] SyntheticGguf()
    {
        using var ms = new MemoryStream();
        using var w = new BinaryWriter(ms, Encoding.UTF8);
        void Str(string s) { var b = Encoding.UTF8.GetBytes(s); w.Write((ulong)b.Length); w.Write(b); }
        w.Write(Gguf.Magic);
        w.Write(3u);
        w.Write(2UL); // tensors
        w.Write(9UL); // key/value pairs
        Str("general.architecture"); w.Write(8u); Str("qwen3");
        Str("general.name"); w.Write(8u); Str("Qwen3 1.7B");
        Str("general.license"); w.Write(8u); Str("apache-2.0");
        Str("qwen3.context_length"); w.Write(4u); w.Write(40960u);
        Str("tokenizer.ggml.tokens"); w.Write(9u); w.Write(8u); w.Write(3UL); Str("a"); Str("bb"); Str("سلام");
        Str("tokenizer.ggml.scores"); w.Write(9u); w.Write(6u); w.Write(3UL); w.Write(0.5f); w.Write(1.5f); w.Write(2.5f);
        Str("general.file_type"); w.Write(10u); w.Write(15UL);
        Str("qwen3.rope.freq_base"); w.Write(6u); w.Write(1000000f);
        Str("tokenizer.ggml.add_bos_token"); w.Write(7u); w.Write((byte)0);
        w.Write(new byte[64]); // tensor infos follow in a real file
        w.Flush();
        return ms.ToArray();
    }

    [Fact]
    public void Gguf_header_is_read_and_arrays_are_skipped()
    {
        var info = Gguf.Read(new MemoryStream(SyntheticGguf()));
        Assert.Equal(3u, info.Version);
        Assert.Equal(2, info.TensorCount);
        Assert.Equal("qwen3", info.Architecture);
        Assert.Equal("Qwen3 1.7B", info.Name);
        Assert.Equal("apache-2.0", info.License);
        Assert.Equal(40960, info.ContextLength);
        Assert.Null(info.PoolingType);
        Assert.Equal(15UL, info.Values["general.file_type"]);
        Assert.False((bool)info.Values["tokenizer.ggml.add_bos_token"]!);
        Assert.False(info.Values.ContainsKey("tokenizer.ggml.tokens"));
    }

    [Fact]
    public void Gguf_damaged_files_are_rejected()
    {
        Assert.Throws<InvalidDataException>(() => Gguf.Read(new MemoryStream(Encoding.ASCII.GetBytes("PK\u0003\u0004 not a model"))));
        var truncated = SyntheticGguf()[..60];
        Assert.Throws<EndOfStreamException>(() => Gguf.Read(new MemoryStream(truncated)));
    }

    [Fact]
    public void Model_files_are_copied_with_their_hash()
    {
        var dir = Path.Combine(Path.GetTempPath(), "raval-models-" + Guid.NewGuid().ToString("N"));
        Directory.CreateDirectory(dir);
        try
        {
            var src = Path.Combine(dir, "source.gguf");
            var data = SyntheticGguf();
            File.WriteAllBytes(src, data);
            var expected = Convert.ToHexString(SHA256.HashData(data)).ToLowerInvariant();
            var dest = Path.Combine(dir, "models", "source.gguf");
            Assert.Equal(expected, ModelFiles.CopyVerified(src, dest, null, null));
            Assert.Equal(data, File.ReadAllBytes(dest));
            // the same file with its known hash is not copied again
            Assert.Equal(expected, ModelFiles.CopyVerified(src, dest, expected.ToUpperInvariant(), null));
            // a wrong hash fails and leaves nothing behind
            var other = Path.Combine(dir, "models", "other.gguf");
            Assert.Throws<SetupException>(() => ModelFiles.CopyVerified(src, other, new string('0', 64), null));
            Assert.False(File.Exists(other));
            Assert.False(File.Exists(other + ".part"));
        }
        finally { Directory.Delete(dir, true); }
    }
}
