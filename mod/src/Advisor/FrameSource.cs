using System;
using System.Collections.Generic;
using System.IO;
using SpireHost.Driver;
using SpireHost.Obs.Encoding;
using SpireHost.Obs.Schema;
using SpireHost.Obs.Vocab;

namespace SpireAdvisor.Advisor;

/// <summary>
/// The host's observation encoder (HostSrc, unmodified) with the vocabulary the checkpoint was trained on and the RESET
/// flags of training (795 = AUTO_SINGLE | MAP_IN_COMBAT | UPGRADE_PREVIEWS | TARGET_PREVIEWS | FORECAST | CALC, TEAM view).
/// Loading follows host SpireHost.Obs/ObsRuntime.cs Load, except that the vocabulary is matched to the running game by
/// version and names (the macOS and Windows builds of v0.113.1 have different sts2.dll hashes and the same names).
/// </summary>
public sealed class FrameSource
{
    public const int ResetFlags = 795;

    public readonly VocabSet Vocab;
    public readonly int CatalogHash;
    public readonly ObsEncoder Encoder;

    /// <summary>The canonical card-class provider (host ObsModule.ClassEncoder: default options).</summary>
    public readonly ObsEncoder ClassProvider;

    public FrameSource(string vocabDir, string gameVersion)
    {
        string vp = Path.Combine(vocabDir, "vocab.json");
        string cp = Path.Combine(vocabDir, "catalog.json");
        Vocab = VocabSet.FromJson(CanonicalJson.ParseFile(vp));
        object? catalog = CanonicalJson.ParseFile(cp);
        CatalogHash = CanonicalJson.Hash(catalog);
        if (Vocab.GameVersion != gameVersion)
        {
            throw new InvalidOperationException($"vocabulary {vp} is for game {Vocab.GameVersion}, the running game is {gameVersion}");
        }
        if (catalog is not JObj root || !root.TryGetValue("vocab_hash", out object? vh) || vh == null || unchecked((int)Convert.ToInt64(vh)) != Vocab.Hash)
        {
            throw new InvalidOperationException($"catalog {cp} does not belong to vocabulary 0x{unchecked((uint)Vocab.Hash):X8}");
        }
        List<string> missing = new List<string>();
        foreach (KeyValuePair<string, List<string>> kv in VocabExport.CurrentNames(out _))
        {
            if (!Vocab.Has(kv.Key))
            {
                missing.Add("category " + kv.Key);
                continue;
            }
            foreach (string n in kv.Value)
            {
                if (!Vocab[kv.Key].Index.ContainsKey(n))
                {
                    missing.Add(kv.Key + ":" + n);
                }
            }
        }
        if (missing.Count > 0)
        {
            throw new InvalidOperationException($"vocabulary {vp} lacks {missing.Count} name(s) of the running game: " + string.Join(", ", missing.GetRange(0, Math.Min(8, missing.Count))));
        }
        Templates tpl = new Templates();
        Encoder = new ObsEncoder(Vocab, tpl) { CatalogHash = CatalogHash, Options = EncoderOptions.FromResetFlags(ResetFlags, 0, -1) };
        ClassProvider = new ObsEncoder(Vocab, tpl) { CatalogHash = CatalogHash };
    }

    public uint VocabHash => unchecked((uint)Vocab.Hash);

    /// <summary>Encodes an OBS frame; the bytes are copied (the encoder reuses its buffer).</summary>
    public byte[] Encode(Decision d, int episodeId, int stepId, int autoSteps)
    {
        Encoder.EncodeDecision(d, episodeId, stepId, autoSteps);
        return Encoder.Payload.ToArray();
    }

    /// <summary>A content hash of a frame without the words that change between identical states (episode, step, auto steps, host time).</summary>
    public static ulong ContentHash(byte[] frame)
    {
        ulong h = 14695981039346656037UL;
        for (int i = 0; i < frame.Length; i++)
        {
            int word = i >> 2;
            if (word == Hd.EpisodeId || word == Hd.StepId || word == Hd.AutoSteps || word == Hd.HostUs)
            {
                continue;
            }
            h ^= frame[i];
            h *= 1099511628211UL;
        }
        return h;
    }
}
