/*
    GhostStrike - CounterStrikeSharp (CS2) port
    Original SourceMod plugin: Copyright (C) 2016 Kinsi (https://github.com/kinsi55/CSGO-GhostStrike)
    Port: 2026, same license.

    This program is free software: you can redistribute it and/or modify
    it under the terms of the GNU General Public License as published by
    the Free Software Foundation, either version 3 of the License, or
    (at your option) any later version.

    This program is distributed in the hope that it will be useful,
    but WITHOUT ANY WARRANTY; without even the implied warranty of
    MERCHANTABILITY or FITNESS FOR A PARTICULAR PURPOSE.  See the
    GNU General Public License for more details.

    You should have received a copy of the GNU General Public License
    along with this program.  If not, see <http://www.gnu.org/licenses/>.
*/

using System.Drawing;
using CounterStrikeSharp.API;
using CounterStrikeSharp.API.Core;
using CounterStrikeSharp.API.Core.Attributes.Registration;
using CounterStrikeSharp.API.Core.Translations;
using CounterStrikeSharp.API.Modules.Admin;
using CounterStrikeSharp.API.Modules.Commands;
using CounterStrikeSharp.API.Modules.Cvars;
using CounterStrikeSharp.API.Modules.Cvars.Validators;
using CounterStrikeSharp.API.Modules.Entities.Constants;
using CounterStrikeSharp.API.Modules.Timers;
using CounterStrikeSharp.API.Modules.UserMessages;
using CounterStrikeSharp.API.Modules.Utils;
using Microsoft.Extensions.Logging;

namespace GhostStrike;

public class GhostStrike : BasePlugin
{
    public override string ModuleName => "GhostStrike";
    public override string ModuleVersion => "1.3.0-cs2";
    public override string ModuleAuthor => "Kinsi55 (original), CS2 port";
    public override string ModuleDescription => "Custom gamemode: invisible CTs until the bomb is planted anywhere";

    private const int NumSavedPlantPositions = 8;
    private const int SosStartSoundEventId = 208; // CMsgSosStartSoundEvent
    private const string Prefix = " \x01[\x04GhostStrike\x01] ";

    // Cvars (set them in server.cfg / your match config)
    public FakeConVar<bool> Enabled = new("ghoststrike_enable", "Enables/disables GhostStrike", true);
    public FakeConVar<bool> DisableOnEnd = new("ghoststrike_autodisable", "Automatically disable the gamemode on match end", false);
    public FakeConVar<bool> BlockInvisibleDamage = new("ghoststrike_block_invisible_damage", "Block damage dealt to invisible counterterrorists", false);
    public FakeConVar<bool> AllowTrolling = new("ghoststrike_allow_trolling", "Allow invisible CTs to show themselves while holding R (reload)", true);
    public FakeConVar<int> C4Timer = new("ghoststrike_c4timer", "Piped into mp_c4timer when the gamemode is enabled", 60, ConVarFlags.FCVAR_NONE, new RangeValidator<int>(10, 300));
    public FakeConVar<bool> DrawBombLine = new("ghoststrike_show_bomb_guidelines", "Draw a line from every CT to the bomb when it is planted", true);
    public FakeConVar<int> BombGiveDelay = new("ghoststrike_bomb_delay", "Delay in seconds after freeze time until the bomb is given out", 30, ConVarFlags.FCVAR_NONE, new RangeValidator<int>(20, 60));
    public FakeConVar<bool> FullNoblock = new("ghoststrike_full_noblock", "Full noblock instead of pushaway collisions", false);
    public FakeConVar<int> PlantPreventRadius = new("ghoststrike_plant_block_radius", "Minimum distance to previous plant positions to be able to plant (0 = off)", 350, ConVarFlags.FCVAR_NONE, new RangeValidator<int>(0, 800));
    public FakeConVar<int> HpBonusFactor = new("ghoststrike_ct_hp_bonus", "HP bonus multiplier for CTs per Terrorist when there are more than 5 (0 = off)", 15, ConVarFlags.FCVAR_NONE, new RangeValidator<int>(0, 50));

    private bool _active;
    private bool _isPlanted;
    private bool _isWarmup = true;
    private int _bombGiveTimer = -1;
    private CCSPlayerController? _bombClient;
    private readonly bool[] _unhideCt = new bool[65]; // indexed by controller index
    private readonly List<Vector> _previousPlants = new();
    private int _previousPlantsIndex;
    private int _lastPlantBlockMsgTick;

    private bool HidingActive => _active && !_isWarmup && !_isPlanted;

    public override void Load(bool hotReload)
    {
        Enabled.ValueChanged += (_, value) => SetActive(value);

        RegisterListener<Listeners.OnTick>(OnTick);
        RegisterListener<Listeners.CheckTransmit>(OnCheckTransmit);
        RegisterListener<Listeners.OnMapStart>(_ => { _bombClient = null; ResetPreviousPlants(); SetBotsIgnorePlayers(false); if (_active) ApplyServerCvars(); });
        RegisterListener<Listeners.OnClientDisconnect>(slot => { if (slot + 1 < _unhideCt.Length) _unhideCt[slot + 1] = false; });

        HookUserMessage(SosStartSoundEventId, OnSound, HookMode.Pre);
        RegisterListener<Listeners.OnEntityTakeDamagePre>((entity, info) => OnTakeDamage(entity, info));

        AddCommandListener("mp_restartgame", (_, info) =>
        {
            if (info.ArgCount > 1 && info.GetArg(1) != "0") ResetPreviousPlants();
            return HookResult.Continue;
        });

        AddTimer(1.0f, OnSecond, TimerFlags.REPEAT);

        if (Enabled.Value) SetActive(true);
    }

    public override void Unload(bool hotReload)
    {
        SetActive(false);
    }

    [ConsoleCommand("css_ghoststrike", "Enable/disable GhostStrike: css_ghoststrike <0|1>")]
    [CommandHelper(minArgs: 1, usage: "<0|1>", whoCanExecute: CommandUsage.CLIENT_AND_SERVER)]
    [RequiresPermissions("@css/root")]
    public void OnGhostStrikeCommand(CCSPlayerController? caller, CommandInfo info)
    {
        bool on = info.GetArg(1) != "0";
        Enabled.Value = on;
        SetActive(on); // no-op if ValueChanged already did it
        info.ReplyToCommand($"[GhostStrike] {(on ? "enabled" : "disabled")}");
    }

    private void SetActive(bool state)
    {
        if (_active == state) return;
        _active = state;

        if (state)
        {
            ApplyServerCvars();
            Server.ExecuteCommand("mp_restartgame 1");
            Logger.LogInformation("GhostStrike enabled");
            return;
        }

        ResetPreviousPlants();
        Server.ExecuteCommand("mp_plant_c4_anywhere 0");
        Server.ExecuteCommand("mp_give_player_c4 1");
        SetBotsIgnorePlayers(false);
        foreach (var p in Utilities.GetPlayers())
        {
            var pawn = p.PlayerPawn.Value;
            if (pawn == null || !pawn.IsValid) continue;
            SetAlpha(pawn, 255);
            SetCollision(pawn, CollisionGroup.COLLISION_GROUP_PLAYER);
        }
    }

    private void ApplyServerCvars()
    {
        // CS2 replacement for the original's map-wide func_bomb_target
        Server.ExecuteCommand("mp_plant_c4_anywhere 1");
        Server.ExecuteCommand("mp_give_player_c4 0");
        Server.ExecuteCommand($"mp_c4timer {C4Timer.Value}");
        Server.ExecuteCommand("sv_disable_immunity_alpha 1"); // allow semi-transparent ghosts
    }

    private void ResetPreviousPlants()
    {
        _previousPlants.Clear();
        _previousPlantsIndex = 0;
    }

    // ---------- Events ----------

    [GameEventHandler]
    public HookResult OnRoundStart(EventRoundStart @event, GameEventInfo info)
    {
        _bombGiveTimer = -1;
        _bombClient = null;
        _isPlanted = false;
        _isWarmup = Utilities.GetGameRules()?.WarmupPeriod ?? false;
        SetBotsIgnorePlayers(_active && !_isWarmup);
        if (!_active || _isWarmup) return HookResult.Continue;

        var players = Utilities.GetPlayers();
        int hpBonus = players.Count(p => p.Team == CsTeam.Terrorist);
        hpBonus = hpBonus > 5 ? hpBonus * HpBonusFactor.Value : 0;

        foreach (var p in players)
        {
            if (p.Team == CsTeam.CounterTerrorist)
            {
                Chat(p, BlockInvisibleDamage.Value ? "Instructions_CT_1_Invincible" : "Instructions_CT_1_Not_Invincible");
                // shortcut: CS2 can't filter footsteps only (sound events are hashed), all sounds of hidden CTs are blocked
                Chat(p, "Instructions_CT_2_NoSounds");
                if (AllowTrolling.Value) Chat(p, "Instructions_CT_TrollingAllowed");

                var pawn = p.PlayerPawn.Value;
                if (hpBonus > 100 && pawn != null && pawn.IsValid)
                {
                    pawn.Health = hpBonus;
                    Utilities.SetStateChanged(pawn, "CBaseEntity", "m_iHealth");
                }
            }
            else if (p.Team == CsTeam.Terrorist)
            {
                Chat(p, BlockInvisibleDamage.Value ? "Instructions_T_1_Invincible" : "Instructions_T_1_Not_Invincible");
                Chat(p, "Instructions_T_2_BombPlant");
            }
        }

        // In case it's a hostage map, remove all hostages
        foreach (var h in Utilities.FindAllEntitiesByDesignerName<CBaseEntity>("hostage_entity"))
            h.Remove();

        return HookResult.Continue;
    }

    [GameEventHandler]
    public HookResult OnFreezeEnd(EventRoundFreezeEnd @event, GameEventInfo info)
    {
        if (_active) _bombGiveTimer = BombGiveDelay.Value;
        return HookResult.Continue;
    }

    [GameEventHandler]
    public HookResult OnPlayerSpawn(EventPlayerSpawn @event, GameEventInfo info)
    {
        if (!_active || _isWarmup) return HookResult.Continue;
        var player = @event.Userid;
        // Pawn isn't fully set up on the spawn event itself
        Server.NextFrame(() =>
        {
            if (player == null || !player.IsValid) return;
            var pawn = player.PlayerPawn.Value;
            if (pawn == null || !pawn.IsValid) return;
            SetCollision(pawn, FullNoblock.Value ? CollisionGroup.COLLISION_GROUP_DEBRIS : CollisionGroup.COLLISION_GROUP_PUSHAWAY);
            if (player.Team == CsTeam.CounterTerrorist) SetAlpha(pawn, 100);
        });
        return HookResult.Continue;
    }

    // Ragdolls copy the pawn's render color, so make dead CTs opaque again (same frame as the death)
    [GameEventHandler(HookMode.Pre)]
    public HookResult OnPlayerDeath(EventPlayerDeath @event, GameEventInfo info)
    {
        var pawn = @event.Userid?.PlayerPawn.Value;
        if (_active && pawn != null && pawn.IsValid)
        {
            SetAlpha(pawn, 255);
        }
        return HookResult.Continue;
    }

    [GameEventHandler]
    public HookResult OnBombPickup(EventBombPickup @event, GameEventInfo info)
    {
        if (_active && !_isWarmup) _bombClient = @event.Userid;
        return HookResult.Continue;
    }

    [GameEventHandler]
    public HookResult OnBombPlanted(EventBombPlanted @event, GameEventInfo info)
    {
        if (!_active || _isWarmup) return HookResult.Continue;
        _isPlanted = true;
        SetBotsIgnorePlayers(false);
        _bombClient = null;

        // Planted C4 position is only reliable a frame later
        Server.NextFrame(() =>
        {
            var c4 = Utilities.FindAllEntitiesByDesignerName<CPlantedC4>("planted_c4").FirstOrDefault();
            Vector? bombPos = c4?.AbsOrigin is { } o ? new Vector(o.X, o.Y, o.Z) : null;
            if (bombPos != null)
            {
                if (_previousPlants.Count < NumSavedPlantPositions) _previousPlants.Add(bombPos);
                else _previousPlants[_previousPlantsIndex] = bombPos;
                _previousPlantsIndex = (_previousPlantsIndex + 1) % NumSavedPlantPositions;
            }

            foreach (var p in Utilities.GetPlayers().Where(p => p.Team == CsTeam.CounterTerrorist))
            {
                var pawn = p.PlayerPawn.Value;
                if (pawn == null || !pawn.IsValid) continue;
                SetAlpha(pawn, 255);
                if (pawn.Health > 100)
                {
                    pawn.Health = 100;
                    Utilities.SetStateChanged(pawn, "CBaseEntity", "m_iHealth");
                }
                if (bombPos != null && DrawBombLine.Value && p.PawnIsAlive && pawn.AbsOrigin is { } eye)
                    DrawBeam(new Vector(eye.X, eye.Y, eye.Z + pawn.ViewOffset.Z - 4), bombPos, Color.FromArgb(255, 128, 1, 1), 20f);
            }
            if (bombPos != null && DrawBombLine.Value)
                DrawBeam(new Vector(bombPos.X, bombPos.Y, bombPos.Z + 32), bombPos, Color.FromArgb(255, 128, 128, 1), 20f);
        });
        return HookResult.Continue;
    }

    [GameEventHandler]
    public HookResult OnMatchEnd(EventCsWinPanelMatch @event, GameEventInfo info)
    {
        if (DisableOnEnd.Value)
        {
            Enabled.Value = false;
            SetActive(false);
        }
        ResetPreviousPlants();
        return HookResult.Continue;
    }

    [GameEventHandler]
    public HookResult OnPhaseEnd(EventAnnouncePhaseEnd @event, GameEventInfo info)
    {
        ResetPreviousPlants();
        return HookResult.Continue;
    }

    // ---------- Per-tick / per-second logic ----------

    private void OnSecond()
    {
        if (!_active || _isWarmup) return;

        if (_bombGiveTimer > 0)
        {
            if (Utilities.GetPlayers().Any(p => p.Team == CsTeam.Terrorist))
            {
                _bombGiveTimer--;
                foreach (var p in Utilities.GetPlayers())
                    p.PrintToCenterHtml(Loc(p, "Bomb_DeployIn", _bombGiveTimer), 1);
            }
        }
        else if (_bombGiveTimer == 0)
        {
            _bombClient = GetRandomAliveTerrorist();
            if (_bombClient == null) return;

            string name = _bombClient.PlayerName.Replace("<", "&lt;").Replace(">", "&gt;");
            foreach (var p in Utilities.GetPlayers())
            {
                string received = Loc(p, "Bomb_ReceivedBy");
                p.PrintToCenterHtml($"<font color='#ff0000'>{name}</font> {received}!", 5);
                p.PrintToChat($"{Prefix}{ChatColors.Red}{_bombClient.PlayerName}{ChatColors.Default} {received}!");
            }
            _bombClient.GiveNamedItem("weapon_c4");
            _bombGiveTimer = -1;
        }
    }

    private void OnTick()
    {
        if (!HidingActive) return;

        foreach (var p in Utilities.GetPlayers())
        {
            var pawn = p.PlayerPawn.Value;
            if (pawn == null || !pawn.IsValid || !p.PawnIsAlive) continue;

            // CTs can't attack before the plant. T bots neither: CS2 bot vision can't be fooled
            // by a plugin (they'd aimbot the "invisible" CTs), so they get the same block.
            if (p.Team == CsTeam.CounterTerrorist || (p.IsBot && p.Team == CsTeam.Terrorist)) BlockActiveWeapon(pawn);

            if (p.Team == CsTeam.CounterTerrorist)
            {
                if (AllowTrolling.Value)
                {
                    bool unhide = p.Buttons.HasFlag(PlayerButtons.Reload);
                    if (unhide != _unhideCt[p.Index])
                    {
                        _unhideCt[p.Index] = unhide;
                        SetAlpha(pawn, unhide ? 255 : 100);
                        // Plain center text: the HTML panel is shared with the bomb countdown and they overwrite each other
                        p.PrintToCenter(Loc(p, unhide ? "Trolling_NowVisible" : "Trolling_NowHidden"));
                    }
                }

                // Hide from radar
                if (!_unhideCt[p.Index])
                {
                    pawn.EntitySpottedState.Spotted = false;
                    pawn.EntitySpottedState.SpottedByMask[0] = 0;
                    pawn.EntitySpottedState.SpottedByMask[1] = 0;
                }
            }
            else if (p == _bombClient && PlantPreventRadius.Value > 0)
            {
                BlockPlantNearPreviousSpots(p, pawn);
            }
        }
    }

    private void BlockPlantNearPreviousSpots(CCSPlayerController p, CCSPlayerPawn pawn)
    {
        var weapon = pawn.WeaponServices?.ActiveWeapon.Value;
        if (weapon == null || !weapon.IsValid || weapon.DesignerName != "weapon_c4" || pawn.AbsOrigin == null) return;

        float r = PlantPreventRadius.Value;
        var pos = pawn.AbsOrigin;
        if (!_previousPlants.Any(v => DistSq(v, pos) <= r * r)) return;

        var c4 = new CC4(weapon.Handle);
        weapon.NextPrimaryAttackTick = Server.TickCount + 2;
        Utilities.SetStateChanged(weapon, "CBasePlayerWeapon", "m_nNextPrimaryAttackTick");
        if (c4.StartedArming)
        {
            c4.StartedArming = false;
            Utilities.SetStateChanged(weapon, "CC4", "m_bStartedArming");
        }

        if (p.Buttons.HasFlag(PlayerButtons.Attack) && Server.TickCount - _lastPlantBlockMsgTick > 64)
        {
            _lastPlantBlockMsgTick = Server.TickCount;
            p.PrintToCenter(Loc(p, "Cannot_Plant_Region"));
        }
    }

    // Hide invisible CTs (pawn + weapons) from Terrorists
    private void OnCheckTransmit(CCheckTransmitInfoList infoList)
    {
        if (!HidingActive) return;

        var hidden = Utilities.GetPlayers()
            .Where(p => p.Team == CsTeam.CounterTerrorist && p.PawnIsAlive && !_unhideCt[p.Index])
            .Select(p => p.PlayerPawn.Value)
            .Where(pawn => pawn != null && pawn.IsValid)
            .ToList();
        if (hidden.Count == 0) return;

        foreach ((CCheckTransmitInfo info, CCSPlayerController? receiver) in infoList)
        {
            if (receiver == null || !receiver.IsValid || receiver.Team != CsTeam.Terrorist) continue;
            foreach (var pawn in hidden)
            {
                info.TransmitEntities.Remove((int)pawn!.Index);
                var weapons = pawn.WeaponServices?.MyWeapons;
                if (weapons == null) continue;
                foreach (var w in weapons)
                    if (w.Value != null && w.Value.IsValid) info.TransmitEntities.Remove((int)w.Value.Index);
            }
        }
    }

    // Remove Terrorists from the recipients of any sound emitted by a hidden CT
    private HookResult OnSound(UserMessage um)
    {
        if (!HidingActive) return HookResult.Continue;

        var source = Utilities.GetEntityFromIndex<CCSPlayerPawn>(um.ReadInt("source_entity_index"));
        if (source == null || !source.IsValid || source.DesignerName != "player" || source.TeamNum != (byte)CsTeam.CounterTerrorist)
            return HookResult.Continue;

        var ownerIndex = source.Controller.Value?.Index ?? 0;
        if (ownerIndex == 0 || ownerIndex >= _unhideCt.Length || _unhideCt[ownerIndex]) return HookResult.Continue;

        foreach (var t in Utilities.GetPlayers().Where(p => p.Team == CsTeam.Terrorist))
            um.Recipients.Remove(t);
        return HookResult.Continue;
    }

    private HookResult OnTakeDamage(CEntityInstance victim, CTakeDamageInfo dmg)
    {
        if (!HidingActive) return HookResult.Continue;

        if (victim.DesignerName != "player") return HookResult.Continue;

        var attacker = dmg.Attacker.Value;
        var victimTeam = new CCSPlayerPawn(victim.Handle).TeamNum;

        // CTs can't hurt anyone before the plant (backup for the attack-tick block, e.g. grenades)
        if (attacker != null && attacker.TeamNum == (byte)CsTeam.CounterTerrorist && attacker.DesignerName == "player")
            return HookResult.Handled;

        if (BlockInvisibleDamage.Value && victimTeam == (byte)CsTeam.CounterTerrorist)
            return HookResult.Handled;

        return HookResult.Continue;
    }

    // ---------- Helpers ----------

    private void Chat(CCSPlayerController p, string key) => p.PrintToChat(Prefix + Loc(p, key));

    // Bots and SourceTV have no valid SteamID, ForPlayer throws for them; fall back to the server language
    private string Loc(CCSPlayerController p, string key, params object[] args) =>
        p.IsBot || p.IsHLTV ? Localizer[key, args].Value : Localizer.ForPlayer(p, key, args);

    private static CCSPlayerController? GetRandomAliveTerrorist()
    {
        var ts = Utilities.GetPlayers().Where(p => p.Team == CsTeam.Terrorist && p.PawnIsAlive).ToList();
        return ts.Count == 0 ? null : ts[Random.Shared.Next(ts.Count)];
    }

    // CS2 bots perceive server-side, CheckTransmit can't hide anyone from them. bot_ignore_players makes
    // them ignore human players, so T bots stop staring at (and giving away) invisible human CTs.
    // shortcut: CT bots stay visible to T bots (the cvar only covers humans); fine for human 5v5 matches.
    private static void SetBotsIgnorePlayers(bool on)
    {
        var cvar = ConVar<bool>.Find("bot_ignore_players"); // via ConVar API: works even if the cvar is cheat-flagged
        if (cvar != null) cvar.Value = on;
    }

    private static void SetAlpha(CCSPlayerPawn pawn, int alpha)
    {
        pawn.RenderMode = RenderMode_t.kRenderTransAlpha;
        pawn.Render = Color.FromArgb(alpha, 255, 255, 255);
        Utilities.SetStateChanged(pawn, "CBaseModelEntity", "m_nRenderMode");
        Utilities.SetStateChanged(pawn, "CBaseModelEntity", "m_clrRender");
    }

    // Keep the active weapon's next attack ~0.5 s ahead, refreshed every tick. Far enough ahead that it
    // hasn't expired when it reaches the client (no predicted shots), and nothing to undo: once the
    // refresh stops (plant, warmup, disable) every weapon is usable again within half a second.
    private static void BlockActiveWeapon(CCSPlayerPawn pawn)
    {
        var w = pawn.WeaponServices?.ActiveWeapon.Value;
        if (w == null || !w.IsValid || w.DesignerName == "weapon_c4") return; // bots must still be able to plant
        int now = Server.TickCount;
        if (w.NextPrimaryAttackTick >= now + 16 && w.NextSecondaryAttackTick >= now + 16) return;
        w.NextPrimaryAttackTick = Math.Max(w.NextPrimaryAttackTick, now + 32);
        w.NextSecondaryAttackTick = Math.Max(w.NextSecondaryAttackTick, now + 32);
        Utilities.SetStateChanged(w, "CBasePlayerWeapon", "m_nNextPrimaryAttackTick");
        Utilities.SetStateChanged(w, "CBasePlayerWeapon", "m_nNextSecondaryAttackTick");
    }

    // Server-side only, like the original (Prop_Data); no SetStateChanged: m_Collision is not networked as a field
    private static void SetCollision(CCSPlayerPawn pawn, CollisionGroup group)
    {
        pawn.Collision.CollisionGroup = (byte)group;
        pawn.Collision.CollisionAttribute.CollisionGroup = (byte)group;
    }

    private void DrawBeam(Vector start, Vector end, Color color, float lifetime)
    {
        var beam = Utilities.CreateEntityByName<CBeam>("beam");
        if (beam == null) return;
        beam.Render = color;
        beam.Width = 2f;
        beam.Teleport(start, new QAngle(0, 0, 0), new Vector(0, 0, 0));
        beam.EndPos.X = end.X;
        beam.EndPos.Y = end.Y;
        beam.EndPos.Z = end.Z;
        beam.DispatchSpawn();
        AddTimer(lifetime, () => { if (beam.IsValid) beam.Remove(); });
    }

    private static float DistSq(Vector a, Vector b)
    {
        float dx = a.X - b.X, dy = a.Y - b.Y, dz = a.Z - b.Z;
        return dx * dx + dy * dy + dz * dz;
    }
}
