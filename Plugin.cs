using System;
using System.Collections.Generic;
using BepInEx;
using BepInEx.Configuration;
using Comfort.Common;
using EFT.ActiveHeadphones;
using EFT.InventoryLogic;
using HarmonyLib;
using UnityEngine;

namespace DeepFriedHeadsets;

/// <summary>
/// Client-side rewrite of the old Deep Fried Headsets server mod. Instead of editing the item database once
/// at server start, it swaps the headset template the game applies to the audio mixer for a tuned copy, so
/// every setting can be changed live from F12 (the game fades the mixer to the new values).
///
/// All dB values (volumes, send levels, compressor gain/threshold) are OFFSETS: the old mod multiplied
/// them, which did nothing for headsets whose value is 0 dB (e.g. HeadphonesMixerVolume on every headset
/// except one) and made negative values quieter when the multiplier went up.
/// </summary>
[BepInPlugin(Guid, "shwng's Deep Fried Headsets", "5.0.0")]
public class Plugin : BaseUnityPlugin
{
    public const string Guid = "shwng.deepfriedheadsets";

    private const string General = "1. General";
    private const string Volume = "2. Volume (dB, added)";
    private const string Amplified = "3. What The Headset Amplifies (dB, added)";
    private const string Compressor = "4. Compressor";
    private const string Eq = "5. EQ And Filters (multipliers)";
    private const string Other = "6. Other";

    private static readonly string[] MuffleTemplates = { "LowMute", "StrongMute" };

    internal static Plugin Instance;

    private Harmony _harmony;

    private ConfigEntry<bool> _enabled, _helmets, _log;
    private ConfigEntry<KeyboardShortcut> _toggleKey;
    private ConfigEntry<float> _headsetVolume, _outsideVolume, _ambientVolume, _reverbVolume;
    private ConfigEntry<float> _ownSounds, _otherPlayers, _guns, _ambientSend, _envCommon, _envNature, _envTechnical, _reverbSend;
    private ConfigEntry<float> _compGain, _compThreshold, _compAttack, _compRelease;
    private ConfigEntry<float> _eqGain, _eqFrequency, _eqQ, _highpass, _highpassResonance, _lowpass;
    private ConfigEntry<float> _distortion, _rolloff;

    // The template the game asked for, and the tuned copy we gave it instead.
    private HeadphonesTemplate _original, _tuned;
    private float _dirtyAt = -1f;

    private void Awake()
    {
        Instance = this;

        _enabled = Config.Bind(General, "Enabled", true, "Off = vanilla headsets. Switch it while listening to compare.");
        _toggleKey = Config.Bind(General, "Toggle Key", KeyboardShortcut.Empty, "Switches Enabled (quick A/B).");
        _helmets = Config.Bind(General, "Affect Helmet Muffling", false,
            "Also tune the muffled sound of helmets / face covers without a headset.");
        _log = Config.Bind(General, "Log Values", false, "Writes the original and tuned values to LogOutput.log on every apply.");

        _headsetVolume = Db(Volume, "Headset Volume", 0f, -20f, 20f, "Overall headset output (HeadphonesMixerVolume).");
        _outsideVolume = Db(Volume, "Outside Sound Volume", 0f, -20f, 20f,
            "The unprocessed sound mixed under the headset (DryVolume). Headsets keep it at -60, so small changes do nothing.");
        _ambientVolume = Db(Volume, "Ambient Volume", 0f, -30f, 30f, "Wind, rain, background (AmbientVolume).");
        _reverbVolume = Db(Volume, "Reverb Volume", 80f, -80f, 80f,
            "Echo / reverb return (EffectsReturnsGroupVolume). Result is capped at 0 dB: +80 = full reverb on every headset (old mod's setting).");

        _ownSounds = Db(Amplified, "Your Sounds", 6f, -20f, 20f, "Your own footsteps, gear, breathing (ClientPlayerCompressorSendLevel).");
        _otherPlayers = Db(Amplified, "Other Players And Bots", 2f, -20f, 20f,
            "Footsteps and gear of others (NpcCompressorSendLevel + ObservedPlayerCompressorSendLevel).");
        _guns = Db(Amplified, "Guns", 2f, -20f, 20f, "Shots, reloads, device clicks (GunsCompressorSendLevel).");
        _ambientSend = Db(Amplified, "Ambient", -13f, -40f, 20f,
            "Ambient noise into the headset. Negative = quieter background (the old mod's x2 was about -13).");
        _envCommon = Db(Amplified, "Environment - Common", 0f, -20f, 20f, "Doors, objects, misc world sounds (EnvCommonCompressorSendLevel).");
        _envNature = Db(Amplified, "Environment - Nature", 0f, -20f, 20f, "Birds, leaves, water (EnvNatureCompressorSendLevel).");
        _envTechnical = Db(Amplified, "Environment - Technical", 0f, -20f, 20f, "Machines, generators, fans (EnvTechnicalCompressorSendLevel).");
        _reverbSend = Db(Amplified, "Reverb", 80f, -80f, 80f,
            "Echo / reverb into the headset (EffectsReturnsCompressorSendLevel). Capped at 0 dB: +80 = full (old mod's setting).");

        _compGain = Db(Compressor, "Gain", 0f, -10f, 20f, "Make-up gain after compression: boosts quiet sounds (CompressorGain).");
        _compThreshold = Db(Compressor, "Threshold", 0f, -20f, 20f,
            "Lower = loud sounds get squashed earlier (CompressorThreshold).");
        _compAttack = Mul(Compressor, "Attack", 1f, 0.1f, 5f, "How fast the headset ducks a loud sound.");
        _compRelease = Mul(Compressor, "Release", 1f, 0.1f, 5f, "How fast the volume comes back after a loud sound.");

        _eqGain = Mul(Eq, "EQ Band Gain", 2f, 0f, 3f, "Multiplies the 3 EQ band gains (1 = vanilla). The 'deep fried' part.");
        _eqFrequency = Mul(Eq, "EQ Band Frequency", 1f, 0.25f, 4f, "Moves the 3 EQ bands.");
        _eqQ = Mul(Eq, "EQ Band Width (Q)", 1f, 0.25f, 4f, "Width of the 3 EQ bands.");
        _highpass = Mul(Eq, "Highpass Frequency", 1f, 0.1f, 4f, "Lower = more bass gets through.");
        _highpassResonance = Mul(Eq, "Highpass Resonance", 1f, 0.5f, 4f, "");
        _lowpass = Mul(Eq, "Lowpass Frequency", 1f, 0.25f, 1f, "Lower = duller, less treble.");

        _distortion = Mul(Other, "Distortion", 1f, 0f, 3f, "Headset distortion amount.");
        _rolloff = Mul(Other, "Hearing Distance", 1f, 0.8f, 1.3f,
            "Multiplies the headset's RolloffMultiplier. Higher = sounds carry further but also seem closer.");

        Config.SettingChanged += (_, __) => _dirtyAt = Time.unscaledTime;

        _harmony = new Harmony(Guid);
        _harmony.Patch(AccessTools.Method(typeof(ActiveHeadphonesController), nameof(ActiveHeadphonesController.ApplyTemplate)),
            prefix: new HarmonyMethod(typeof(Plugin), nameof(ApplyTemplatePrefix)));

        // Hot reload / late load: re-apply what is playing now so it goes through the patch.
        Reapply();
        Logger.LogInfo("Deep Fried Headsets loaded");
    }

    private ConfigEntry<float> Db(string section, string key, float def, float min, float max, string desc) =>
        Config.Bind(section, key, def, new ConfigDescription(desc + " 0 = vanilla.", new AcceptableValueRange<float>(min, max)));

    private ConfigEntry<float> Mul(string section, string key, float def, float min, float max, string desc) =>
        Config.Bind(section, key, def, new ConfigDescription((desc + " 1 = vanilla.").Trim(), new AcceptableValueRange<float>(min, max)));

    private void Update()
    {
        if (_toggleKey.Value.IsDown()) _enabled.Value = !_enabled.Value;

        // Re-apply shortly after the last change (a dragged slider fires many changes).
        if (_dirtyAt >= 0f && Time.unscaledTime - _dirtyAt > 0.1f)
        {
            _dirtyAt = -1f;
            Reapply();
        }
    }

    private void Reapply()
    {
        try
        {
            BetterAudio audio = Singleton<BetterAudio>.Instantiated ? Singleton<BetterAudio>.Instance : null;
            if (audio == null) return;
            HeadphonesTemplate current = audio.CurrentHeadphonesTemplate;
            audio.ApplyHeadphonesTemplate(current == _tuned && _original != null ? _original : current);
        }
        catch (Exception e)
        {
            Logger.LogWarning("reapply failed: " + e.Message);
        }
    }

    private static void ApplyTemplatePrefix(ref HeadphonesTemplate template)
    {
        Plugin p = Instance;
        if (p == null || template == null) return;
        try
        {
            // The game re-applies its current template (= our copy) after some events; map it back.
            if (template == p._tuned && p._original != null) template = p._original;
            p._original = template;
            p._tuned = null;
            if (!p.ShouldTune(template)) return;
            p._tuned = p.Tune(template);
            if (p._log.Value) p.LogValues(template, p._tuned);
            template = p._tuned;
        }
        catch (Exception e)
        {
            p.Logger.LogError("tune failed: " + e);
        }
    }

    private bool ShouldTune(HeadphonesTemplate t)
    {
        if (!_enabled.Value || t.IsDefault()) return false;
        if (Array.IndexOf(MuffleTemplates, t.ShortName) >= 0) return _helmets.Value;
        return true;
    }

    private static readonly System.Reflection.MethodInfo Clone = AccessTools.Method(typeof(object), "MemberwiseClone");

    private HeadphonesTemplate Tune(HeadphonesTemplate o)
    {
        var t = (HeadphonesTemplate)Clone.Invoke(o, null);

        t.HeadphonesMixerVolume = Vol(o.HeadphonesMixerVolume, _headsetVolume.Value);
        t.DryVolume = Vol(o.DryVolume, _outsideVolume.Value);
        t.AmbientVolume = Vol(o.AmbientVolume, _ambientVolume.Value);
        t.EffectsReturnsGroupVolume = Mathf.Clamp(o.EffectsReturnsGroupVolume + _reverbVolume.Value, -80f, 0f);

        t.ClientPlayerCompressorSendLevel = Send(o.ClientPlayerCompressorSendLevel, _ownSounds.Value);
        t.NpcCompressorSendLevel = Send(o.NpcCompressorSendLevel, _otherPlayers.Value);
        t.ObservedPlayerCompressorSendLevel = Send(o.ObservedPlayerCompressorSendLevel, _otherPlayers.Value);
        t.GunsCompressorSendLevel = Send(o.GunsCompressorSendLevel, _guns.Value);
        t.AmbientCompressorSendLevel = Send(o.AmbientCompressorSendLevel, _ambientSend.Value);
        t.EnvCommonCompressorSendLevel = Send(o.EnvCommonCompressorSendLevel, _envCommon.Value);
        t.EnvNatureCompressorSendLevel = Send(o.EnvNatureCompressorSendLevel, _envNature.Value);
        t.EnvTechnicalCompressorSendLevel = Send(o.EnvTechnicalCompressorSendLevel, _envTechnical.Value);
        t.EffectsReturnsCompressorSendLevel = Mathf.Clamp(o.EffectsReturnsCompressorSendLevel + _reverbSend.Value, -80f, 0f);

        // Unity compressor ranges: threshold -60..0 dB, gain 0..30 dB, attack/release ms.
        t.CompressorGain = Mathf.Clamp(o.CompressorGain + _compGain.Value, 0f, 30f);
        t.CompressorThreshold = Mathf.Clamp(o.CompressorThreshold + _compThreshold.Value, -60f, 0f);
        t.CompressorAttack = Mathf.Clamp(o.CompressorAttack * _compAttack.Value, 0f, 1000f);
        t.CompressorRelease = Mathf.Clamp(o.CompressorRelease * _compRelease.Value, 0f, 5000f);

        // Unity ParamEQ: gain 0.05..3 (linear), center 20..22000 Hz, octave range 0.2..5.
        t.EQBand1Gain = Mathf.Clamp(o.EQBand1Gain * _eqGain.Value, 0.05f, 3f);
        t.EQBand2Gain = Mathf.Clamp(o.EQBand2Gain * _eqGain.Value, 0.05f, 3f);
        t.EQBand3Gain = Mathf.Clamp(o.EQBand3Gain * _eqGain.Value, 0.05f, 3f);
        t.EQBand1Frequency = Hz(o.EQBand1Frequency * _eqFrequency.Value);
        t.EQBand2Frequency = Hz(o.EQBand2Frequency * _eqFrequency.Value);
        t.EQBand3Frequency = Hz(o.EQBand3Frequency * _eqFrequency.Value);
        t.EQBand1Q = Mathf.Clamp(o.EQBand1Q * _eqQ.Value, 0.2f, 5f);
        t.EQBand2Q = Mathf.Clamp(o.EQBand2Q * _eqQ.Value, 0.2f, 5f);
        t.EQBand3Q = Mathf.Clamp(o.EQBand3Q * _eqQ.Value, 0.2f, 5f);
        t.HighpassFreq = Mathf.RoundToInt(Hz(o.HighpassFreq * _highpass.Value));
        t.HighpassResonance = Mathf.Clamp(o.HighpassResonance * _highpassResonance.Value, 1f, 10f);
        t.LowpassFreq = Mathf.RoundToInt(Hz(o.LowpassFreq * _lowpass.Value));

        t.Distortion = Mathf.Clamp01(o.Distortion * _distortion.Value);
        t.RolloffMultiplier = Mathf.Clamp(o.RolloffMultiplier * _rolloff.Value, 0.5f, 2f);
        return t;
    }

    private static float Vol(float v, float add) => Mathf.Clamp(v + add, -80f, 20f);
    private static float Send(float v, float add) => Mathf.Clamp(v + add, -80f, 10f);
    private static float Hz(float v) => Mathf.Clamp(v, 10f, 22000f);

    private void LogValues(HeadphonesTemplate o, HeadphonesTemplate t)
    {
        var parts = new List<string>();
        foreach (var f in AccessTools.GetDeclaredFields(typeof(HeadphonesTemplate)))
        {
            if (f.IsStatic) continue;
            object a = f.GetValue(o), b = f.GetValue(t);
            parts.Add(Equals(a, b) ? f.Name + "=" + a : f.Name + "=" + a + "->" + b);
        }
        Logger.LogInfo("headset " + o.ShortName + ": " + string.Join(", ", parts.ToArray()));
    }

    private void OnDestroy()
    {
        // Hot reload / shutdown: put the vanilla template back.
        HeadphonesTemplate original = _original;
        bool wasTuned = _tuned != null;
        _harmony?.UnpatchSelf();
        Instance = null;
        if (!wasTuned || original == null) return;
        try
        {
            if (Singleton<BetterAudio>.Instantiated) Singleton<BetterAudio>.Instance.ApplyHeadphonesTemplate(original);
        }
        catch (Exception) { }
    }
}
