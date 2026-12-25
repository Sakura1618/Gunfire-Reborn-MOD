// ============================================================================================
// GRAssist.EspTables — pure-data ESP classification for Gunfire Reborn (build 27663057).
// Owner: refmining workstream. Data + pure mapping ONLY: no Unity/Il2Cpp types, no game
// references, no side effects, no allocations, net6.0-compatible (C# 10).
//
// Source of truth: build/dump-27663057/api-27663057.txt (IL2CPP reflection).
//   ServerDefine.FightType: api-27663057:3451-3682 (selected members, values verified).
//   Drop_Define:            api-27663057:1010-1016 (ITEM SIDs, NOT shapes - see the correction below).
//   AUTO_PICK_DEFINE:       api-27663057:36-51 (auto-pickable ground-item shape ids).
// Mapping rationale + per-member citations: GRMod/docs/evidence/esp-mapping.md.
// 2026-10-09: WARRIOR_OBSTACLE_NORMAL + WARRIOR_OBSTACLE_STATICTRAN re-mapped Portal -> Other
//             (generic scenery obstacle incl. jars/pots; static gate — both excluded by default).
// v0.23.0:    (a) EspCategory.Craftsman / .Peddler deleted - every interactive NPC is EspCategory.Npc now
//                 (docs/evidence/npc-ui-evidence.md 2); (b) DropKind + DropKindOf added: the 39 drop members split
//                 into 12 user-facing groups (docs/evidence/drop-categories-evidence.md 4).
//             Drop_Define CORRECTION: its constants are item SIDs, not shapes. Proof: DropMedic = 5504 is SID
//             5504 (包子) while shape 5504 is 刀币掉落, and DropKey = 5505 is SID 5505 (钥匙) while shape
//             5505 is 功能图纸掉落. Never classify a drop with it (or with SID at all).
// ============================================================================================

namespace GRAssist
{
    /// <summary>ESP category for a ServerDefine.FightType value (or a ground-item Shape).</summary>
    public enum EspCategory
    {
        None = 0,
        Enemy = 1,
        Chest = 2,
        // 3 / 4 were Craftsman / Peddler; both were deleted in v0.23.0 (every interactive NPC is Npc now).
        // The gaps are harmless: nothing persists a category as an int (the only cast is the in-memory
        // _nameCache key), so the remaining values are kept stable.
        Drop = 5,
        Portal = 6,
        Other = 7,
        Vault = 8,   // v0.13.0: the 金库 (vault) family - destructible obstacles the player must shoot open
        Npc = 9,     // v0.22.0: NPC entities - v0.23.0: EVERY interactive NPC (docs/evidence/npc-ui-evidence.md 2)
    }

    /// <summary>
    /// v0.23.0: user-facing sub-kind of a ground drop (EspCategory.Drop). Pure data.
    /// The 39 NWARRIOR_DROP_* members partition into these 12 groups; NWARRIOR_DROP_BULLET is the only
    /// member whose group depends on the SHAPE (4508 = 手雷, every other shape = 弹药).
    /// Evidence: docs/evidence/drop-categories-evidence.md 1 + 4.
    /// </summary>
    public enum DropKind
    {
        None = 0,        // not a drop entity
        Weapon = 1,      // 武器
        Ammo = 2,        // 弹药
        Throwable = 3,   // 手雷/投掷
        Consumable = 4,  // 药品/食物
        Currency = 5,    // 金币/精魄
        Relic = 6,       // 秘卷/遗物
        KeyQuest = 7,    // 钥匙/任务
        Material = 8,    // 图纸/材料
        Season = 9,      // 赛季物品
        Revive = 10,     // 复活
        Special = 11,    // 宝藏/特殊
        Unknown = 12,    // 未知掉落 (SUMMONSOUL + future drop-family members)
    }

    /// <summary>
    /// Data-only classification tables. Nothing here touches Unity or the game runtime.
    /// Classify() exact-matches every enumerated FightType member, then falls back to the
    /// family bit masks for values a future build may add (monster 0x08000000 -> Enemy,
    /// drop 0x01000000 -> Drop, npc 0x02000000 -> Other); anything else is None.
    /// </summary>
    public static class EspTables
    {
        // ------------------------------------------------------------------------------------
        // ServerDefine.FightType constants — verbatim from api-27663057:3453-3682.
        // ------------------------------------------------------------------------------------
        // --- Enemy — monster family (drawn as hostiles) (44) ---
        public const int FIGHTTYPE_WARRIOR_MONSTER                      =  134217728; // api-27663057:3455
        public const int FIGHTTYPE_WARRIOR_NORMAL                       =  134221824; // api-27663057:3502
        public const int FIGHTTYPE_WARRIOR_ELITE                        =  134225920; // api-27663057:3503
        public const int FIGHTTYPE_WARRIOR_BOSS                         =  134234112; // api-27663057:3504
        public const int FIGHTTYPE_WARRIOR_NORBADGER                    =  134221825; // api-27663057:3534
        public const int FIGHTTYPE_WARRIOR_NORSMANEAR                   =  134221826; // api-27663057:3535
        public const int FIGHTTYPE_WARRIOR_NORSMAFAR                    =  134221827; // api-27663057:3536
        public const int FIGHTTYPE_WARRIOR_NORMEDNEAR                   =  134221828; // api-27663057:3537
        public const int FIGHTTYPE_WARRIOR_NORMEDFAR                    =  134221829; // api-27663057:3538
        public const int FIGHTTYPE_WARRIOR_NORHEVNEAR                   =  134221830; // api-27663057:3539
        public const int FIGHTTYPE_WARRIOR_NORHEVFAR                    =  134221831; // api-27663057:3540
        public const int FIGHTTYPE_WARRIOR_NORTHROW                     =  134221832; // api-27663057:3541
        public const int FIGHTTYPE_WARRIOR_NORSNIPE                     =  134221833; // api-27663057:3542
        public const int FIGHTTYPE_WARRIOR_NORMAGIC                     =  134221834; // api-27663057:3543
        public const int FIGHTTYPE_WARRIOR_NORFOOT                      =  134221835; // api-27663057:3544
        public const int FIGHTTYPE_WARRIOR_NORFLY                       =  134221836; // api-27663057:3545
        public const int FIGHTTYPE_WARRIOR_NORDART                      =  134221839; // api-27663057:3546
        public const int FIGHTTYPE_WARRIOR_NORBATTERY                   =  134221840; // api-27663057:3547
        public const int FIGHTTYPE_WARRIOR_NORPETRO                     =  134221841; // api-27663057:3548
        public const int FIGHTTYPE_WARRIOR_NORLARGESUMMON               =  134221843; // api-27663057:3549
        public const int FIGHTTYPE_WARRIOR_NORRIDE                      =  134221844; // api-27663057:3550
        public const int FIGHTTYPE_WARRIOR_NORCANNONFODDER              =  134221845; // api-27663057:3551
        public const int FIGHTTYPE_WARRIOR_NORPART                      =  134221846; // api-27663057:3552
        public const int FIGHTTYPE_WARRIOR_NODURABILITY                 =  134221847; // api-27663057:3553
        public const int FIGHTTYPE_WARRIOR_ELIBADGER                    =  134225921; // api-27663057:3554
        public const int FIGHTTYPE_WARRIOR_ELISMANEAR                   =  134225922; // api-27663057:3555
        public const int FIGHTTYPE_WARRIOR_ELISMAFAR                    =  134225923; // api-27663057:3556
        public const int FIGHTTYPE_WARRIOR_ELIMEDNEAR                   =  134225924; // api-27663057:3557
        public const int FIGHTTYPE_WARRIOR_ELIMEDFAR                    =  134225925; // api-27663057:3558
        public const int FIGHTTYPE_WARRIOR_ELIHEVNEAR                   =  134225926; // api-27663057:3559
        public const int FIGHTTYPE_WARRIOR_ELIHEVFAR                    =  134225927; // api-27663057:3560
        public const int FIGHTTYPE_WARRIOR_ELITHROW                     =  134225928; // api-27663057:3561
        public const int FIGHTTYPE_WARRIOR_ELISNIPE                     =  134225929; // api-27663057:3562
        public const int FIGHTTYPE_WARRIOR_ELIMAGIC                     =  134225930; // api-27663057:3563
        public const int FIGHTTYPE_WARRIOR_ELIFOOT                      =  134225931; // api-27663057:3564
        public const int FIGHTTYPE_WARRIOR_ELIDART                      =  134225935; // api-27663057:3565
        public const int FIGHTTYPE_WARRIOR_ELIBATTERY                   =  134225936; // api-27663057:3566
        public const int FIGHTTYPE_WARRIOR_ELIPETRO                     =  134225937; // api-27663057:3567
        public const int FIGHTTYPE_WARRIOR_ELIRIDE                      =  134225940; // api-27663057:3568
        public const int FIGHTTYPE_WARRIOR_ELICANNONFODDER              =  134225941; // api-27663057:3569
        public const int FIGHTTYPE_WARRIOR_ELIPART                      =  134225942; // api-27663057:3570
        public const int FIGHTTYPE_WARRIOR_BOSSSTAT                     =  134234381; // api-27663057:3571
        public const int FIGHTTYPE_WARRIOR_BOSSDM                       =  134234637; // api-27663057:3572
        public const int FIGHTTYPE_WARRIOR_BOSSCANNON                   =  134235149; // api-27663057:3573

        // --- Chest — boxes / golden cups / event chests (10) ---
        public const int FIGHTTYPE_NWARRIOR_NPC_ITEMBOX                 =   33554433; // api-27663057:3646
        public const int FIGHTTYPE_NWARRIOR_NPC_PASSBOX                 =   33554436; // api-27663057:3649
        public const int FIGHTTYPE_NWARRIOR_NPC_LOCKEDBOX               =   33554438; // api-27663057:3651
        public const int FIGHTTYPE_NWARRIOR_NPC_MAGICBOX                =   33554440; // api-27663057:3653
        public const int FIGHTTYPE_NWARRIOR_NPC_EVENT                   =   33554441; // api-27663057:3654 (model 5527 "NPC事件" - no marker/class, stays a container [OPEN])
        public const int FIGHTTYPE_NWARRIOR_NPC_INITBOX                 =   33554444; // api-27663057:3656
        public const int FIGHTTYPE_NWARRIOR_NPC_GOLDENCUP               =   33554437; // api-27663057:3650
        public const int FIGHTTYPE_NWARRIOR_NPC_LIMITGOLDENCUP          =   33554453; // api-27663057:3665
        public const int FIGHTTYPE_NWARRIOR_NPC_RAREGOLDENCUP           =   33554455; // api-27663057:3667
        public const int FIGHTTYPE_NWARRIOR_NPC_EXCHANGEGOLDENCUP       =   33554468; // api-27663057:3671

        // --- Npc — every interactive NPC entity (19) ---
        // v0.23.0: all 19 settled interactable NPC FightTypes (docs/evidence/npc-ui-evidence.md 2.2). Props that are
        // interactive but not people (campfire / elevator / car / cannon / hookrope) stay Other below; chests
        // and transfer points stay Chest / Portal.
        public const int FIGHTTYPE_NWARRIOR_NPC_SHOP                    =   33554435; // api-27663057:3648 行脚商 (objsignal 1203)
        public const int FIGHTTYPE_NWARRIOR_NPC_SMITH                   =   33554439; // api-27663057:3652 工匠 (objsignal 1204)
        public const int FIGHTTYPE_NWARRIOR_NPC_REFRESH                 =   33554448; // api-27663057:3660 刷新NPC (objsignal 1211)
        public const int FIGHTTYPE_NWARRIOR_NPC_BENEDICTION             =   33554450; // api-27663057:3662 灵佑使 (objsignal 1212)
        public const int FIGHTTYPE_NWARRIOR_NPC_GSCASHSHOP              =   33554451; // api-27663057:3663 奇货商 (objsignal 1213)
        public const int FIGHTTYPE_NWARRIOR_NPC_RELIC                   =   33554456; // api-27663057:3668 秘卷商店 (OCRelicShopNpc; no marker row [OPEN])
        public const int FIGHTTYPE_NWARRIOR_NPC_WEAPONSTORE             =   33554457; // api-27663057:3669 神兵宝库 (objsignal 1217)
        public const int FIGHTTYPE_NWARRIOR_NPC_TASKNPC                 =   33554467; // api-27663057:3670 训练大师 (objsignal 1218)
        public const int FIGHTTYPE_NWARRIOR_NPC_PETSHOP                 =   33554470; // api-27663057:3673 妖灵商人 (objsignal 1222)
        public const int FIGHTTYPE_NWARRIOR_NPC_RELICROLLBOX            =   33554471; // api-27663057:3674 星光使 (objsignal 1224)
        public const int FIGHTTYPE_NWARRIOR_NPC_RELICLOTTERY            =   33554472; // api-27663057:3675 抽奖商人 (objsignal 1225)
        public const int FIGHTTYPE_NWARRIOR_NPC_WANDSHOP                =   33554473; // api-27663057:3676 令牌商人 (objsignal 1230)
        public const int FIGHTTYPE_NWARRIOR_NPC_DICESHOP                =   33554474; // api-27663057:3677 鸿运商人 (objsignal 1231)
        public const int FIGHTTYPE_NWARRIOR_NPC_S7SHOP                  =   33554475; // api-27663057:3678 符石商人 (objsignal 1233)
        public const int FIGHTTYPE_NWARRIOR_NPC_S8SHOP                  =   33554476; // api-27663057:3679 魂坠商人 (objsignal 1236)
        public const int FIGHTTYPE_NWARRIOR_NPC_S8TASKNPC               =   33554477; // api-27663057:3680 S8任务NPC (fightnpc 1076)
        public const int FIGHTTYPE_NWARRIOR_NPC_REFRESHEVENT            =   33554478; // api-27663057:3681 刷新事件 (pairs with REFRESH; no own marker [OPEN])
        public const int FIGHTTYPE_NWARRIOR_NPC_S9SHOP                  =   33554479; // api-27663057:3682 S9赛季商人 (objsignal 1237)
        public const int FIGHTTYPE_NWARRIOR_NPC_ROOMCHALLENGE           =   33554449; // api-27663057:3661 房间挑战 (OCRoomChallegeBoxNpc has GetInteractMsg/SetChallengeState)

        // --- Drop — dropped items (NWARRIOR_DROP_*) (39) ---
        public const int FIGHTTYPE_NWARRIOR_DROP_EQUIP                  =   16777217; // api-27663057:3604
        public const int FIGHTTYPE_NWARRIOR_DROP_DRUG                   =   16777218; // api-27663057:3605
        public const int FIGHTTYPE_NWARRIOR_DROP_BULLET                 =   16777219; // api-27663057:3606
        public const int FIGHTTYPE_NWARRIOR_DROP_CASH                   =   16777220; // api-27663057:3607
        public const int FIGHTTYPE_NWARRIOR_DROP_RELIC                  =   16777221; // api-27663057:3608
        public const int FIGHTTYPE_NWARRIOR_DROP_TRIGGER                =   16777222; // api-27663057:3609
        public const int FIGHTTYPE_NWARRIOR_DROP_KEY                    =   16777223; // api-27663057:3610
        public const int FIGHTTYPE_NWARRIOR_DROP_GRAPHPAPER             =   16777224; // api-27663057:3611
        public const int FIGHTTYPE_NWARRIOR_DROP_GSCASH                 =   16777225; // api-27663057:3612
        public const int FIGHTTYPE_NWARRIOR_DROP_KEYITEM                =   16777226; // api-27663057:3613
        public const int FIGHTTYPE_NWARRIOR_DROP_RELIC_CURSE            =   16777227; // api-27663057:3614
        public const int FIGHTTYPE_NWARRIOR_DROP_TREASURE_DEAD          =   16777228; // api-27663057:3615
        public const int FIGHTTYPE_NWARRIOR_DROP_DEMON                  =   16777229; // api-27663057:3616
        public const int FIGHTTYPE_NWARRIOR_DROP_RELIFE                 =   16777230; // api-27663057:3617
        public const int FIGHTTYPE_NWARRIOR_DROP_RAREITEM               =   16777232; // api-27663057:3618
        public const int FIGHTTYPE_NWARRIOR_DROP_AXE                    =   16777233; // api-27663057:3619
        public const int FIGHTTYPE_NWARRIOR_DROP_ENCHANTING_BULLET      =   16777234; // api-27663057:3620
        public const int FIGHTTYPE_NWARRIOR_DROP_MAGIC_POWER            =   16777235; // api-27663057:3621
        public const int FIGHTTYPE_NWARRIOR_DROP_INKBEAD                =   16777236; // api-27663057:3622
        public const int FIGHTTYPE_NWARRIOR_DROP_DEVICECOMP             =   16777237; // api-27663057:3623
        public const int FIGHTTYPE_NWARRIOR_DROP_PETEGG                 =   16777238; // api-27663057:3624
        public const int FIGHTTYPE_NWARRIOR_DROP_RELIC_BLANK            =   16777239; // api-27663057:3625
        public const int FIGHTTYPE_NWARRIOR_DROP_RELIC_MYSTERY          =   16777240; // api-27663057:3626
        public const int FIGHTTYPE_NWARRIOR_DROP_MAGIC_WAND             =   16777241; // api-27663057:3627
        public const int FIGHTTYPE_NWARRIOR_DROP_WANDCOMP               =   16777242; // api-27663057:3628
        public const int FIGHTTYPE_NWARRIOR_DROP_DICE                   =   16777244; // api-27663057:3629
        public const int FIGHTTYPE_NWARRIOR_DROP_DICESELECTIONPACKET    =   16777246; // api-27663057:3630
        public const int FIGHTTYPE_NWARRIOR_DROP_S7MODULE               =   16777248; // api-27663057:3631
        public const int FIGHTTYPE_NWARRIOR_DROP_S7CRYSTAL              =   16777249; // api-27663057:3632
        public const int FIGHTTYPE_NWARRIOR_DROP_SUMMONSOUL             =   16777250; // api-27663057:3633
        public const int FIGHTTYPE_NWARRIOR_DROP_S8THIRDITEM            =   16777251; // api-27663057:3634
        public const int FIGHTTYPE_NWARRIOR_DROP_S8GEMITEM              =   16777252; // api-27663057:3635
        public const int FIGHTTYPE_NWARRIOR_DROP_DOG_MEDAL              =   16777253; // api-27663057:3636
        public const int FIGHTTYPE_NWARRIOR_DROP_S9TALISMAN             =   16777254; // api-27663057:3637
        public const int FIGHTTYPE_NWARRIOR_DROP_S9_SEAL                =   16777255; // api-27663057:3638
        public const int FIGHTTYPE_NWARRIOR_DROP_S9SEAL_CHOOSE          =   16777256; // api-27663057:3639
        public const int FIGHTTYPE_NWARRIOR_DROP_FAKEECOMMON            =   16777469; // api-27663057:3640
        public const int FIGHTTYPE_NWARRIOR_DROP_FAKEERELIC             =   16777470; // api-27663057:3641
        public const int FIGHTTYPE_NWARRIOR_DROP_FAKEEQUIP              =   16777471; // api-27663057:3642

        // --- Portal — usable transfer NPCs (3) ---
        public const int FIGHTTYPE_NWARRIOR_NPC_TRANSFER                =   33554434; // api-27663057:3647
        public const int FIGHTTYPE_NWARRIOR_NPC_TRANSFERPOS             =   33554452; // api-27663057:3664
        public const int FIGHTTYPE_NWARRIOR_NPC_CONNECTTRANSFER         =   33554454; // api-27663057:3666

        // --- Other — known but not ESP-interesting (structures, traps, summons, devices, pets, interactive props) (80) ---
        public const int FIGHTTYPE_WARRIOR_BUILD                        =  268435456; // api-27663057:3454
        public const int FIGHTTYPE_WARRIOR_BUILD_TRAP                   =  268435968; // api-27663057:3465
        public const int FIGHTTYPE_WARRIOR_OBSTACLE                     =  268435712; // api-27663057:3464
        // Re-mapped from Portal 2026-10-09: generic scenery obstacle (jars/pots etc.), not a transfer point.
        public const int FIGHTTYPE_WARRIOR_OBSTACLE_NORMAL              =  268435713; // api-27663057:3468
        public const int FIGHTTYPE_WARRIOR_OBSTACLE_CTRLGATE            =  268435714; // api-27663057:3469
        public const int FIGHTTYPE_WARRIOR_OBSTACLE_BUNKER              =  268435715; // api-27663057:3470
        public const int FIGHTTYPE_WARRIOR_OBSTACLE_VICCTRL             =  268435716; // api-27663057:3471
        public const int FIGHTTYPE_WARRIOR_OBSTACLE_SIMCTRL             =  268435717; // api-27663057:3472
        public const int FIGHTTYPE_WARRIOR_OBSTACLE_TRANGATE            =  268435718; // api-27663057:3473
        public const int FIGHTTYPE_WARRIOR_OBSTACLE_TRIDESTROY          =  268435719; // api-27663057:3474
        // Re-mapped from Portal 2026-10-09: static gate/structure, not a usable transfer point.
        public const int FIGHTTYPE_WARRIOR_OBSTACLE_STATICTRAN          =  268435720; // api-27663057:3475
        public const int FIGHTTYPE_WARRIOR_OBSTACLE_SLIDEDOOR           =  268435721; // api-27663057:3476
        public const int FIGHTTYPE_WARRIOR_OBSTACLE_BROKENPILLAR        =  268435728; // api-27663057:3477
        public const int FIGHTTYPE_WARRIOR_OBSTACLE_LVTRIDESTORY        =  268435729; // api-27663057:3478
        public const int FIGHTTYPE_WARRIOR_OBSTACLE_HINDER              =  268435730; // api-27663057:3479
        public const int FIGHTTYPE_WARRIOR_TRAP_NORMAL                  =  268435969; // api-27663057:3481
        public const int FIGHTTYPE_WARRIOR_TRAP_STONE                   =  268435970; // api-27663057:3482
        public const int FIGHTTYPE_WARRIOR_TRAP_SMASH                   =  268435971; // api-27663057:3483
        public const int FIGHTTYPE_WARRIOR_TRAP_UPSTONE                 =  268435972; // api-27663057:3484
        public const int FIGHTTYPE_WARRIOR_TRAP_ROTATEPILLAR            =  268435973; // api-27663057:3485
        public const int FIGHTTYPE_WARRIOR_TRAP_VENT                    =  268435974; // api-27663057:3486
        public const int FIGHTTYPE_WARRIOR_TRAP_MOVEPLANE               =  268435975; // api-27663057:3487
        public const int FIGHTTYPE_WARRIOR_TRAP_FAKERPLANK              =  268435976; // api-27663057:3488
        public const int FIGHTTYPE_WARRIOR_TRAP_THUNDERBUCKET           =  268435977; // api-27663057:3489
        public const int FIGHTTYPE_WARRIOR_AIRWALL_PHY                  =  268436481; // api-27663057:3490
        public const int FIGHTTYPE_WARRIOR_STONEPILLAR                  =  268436482; // api-27663057:3491
        public const int FIGHTTYPE_WARRIOR_PERFORM_BUILD                =  268436483; // api-27663057:3492
        public const int FIGHTTYPE_WARRIOR_LUOHOU_PILLAR                =  268436484; // api-27663057:3493
        public const int FIGHTTYPE_WARRIOR_FANGJIANBEI                  =  268436485; // api-27663057:3494
        public const int FIGHTTYPE_WARRIOR_MONSTERBUILD                 =  268436486; // api-27663057:3495
        public const int FIGHTTYPE_WARRIOR_GEYSER                       =  268436487; // api-27663057:3496
        public const int FIGHTTYPE_WARRIOR_MONSTERHINDER                =  268436488; // api-27663057:3497
        public const int FIGHTTYPE_WARRIOR_MONSTERNOPHYRHINDER          =  268436489; // api-27663057:3498
        public const int FIGHTTYPE_WARRIOR_MOVEBUILD                    =  268436496; // api-27663057:3499
        public const int FIGHTTYPE_WARRIOR_SPECIAL                      =  268436480; // api-27663057:3466
        public const int FIGHTTYPE_WARRIOR_PROTEGE                      =  268437504; // api-27663057:3467
        public const int FIGHTTYPE_WARRIOR_PROTEGE_NORMAL               =  268437505; // api-27663057:3500
        public const int FIGHTTYPE_WARRIOR_SUMMON                       =   67108864; // api-27663057:3456
        public const int FIGHTTYPE_WARRIOR_GRENADE                      =   67108865; // api-27663057:3574
        public const int FIGHTTYPE_WARRIOR_ENTITYEFFECT                 =   67108866; // api-27663057:3575
        public const int FIGHTTYPE_WARRIOR_PERFORM                      =   67108867; // api-27663057:3576
        public const int FIGHTTYPE_WARRIOR_SUMMONBUILD                  =   67108868; // api-27663057:3577
        public const int FIGHTTYPE_WARRIOR_CIRCLE                       =   67108869; // api-27663057:3578
        public const int FIGHTTYPE_WARRIOR_BODYPART                     =   67108870; // api-27663057:3579
        public const int FIGHTTYPE_WARRIOR_INKWALL                      =   67108871; // api-27663057:3580
        public const int FIGHTTYPE_WARRIOR_BEACON                       =   67108872; // api-27663057:3581
        public const int FIGHTTYPE_WARRIOR_INCUBATOR                    =   67108873; // api-27663057:3582
        public const int FIGHTTYPE_WARRIOR_SUMMON_BARRIER               =   67108880; // api-27663057:3583
        public const int FIGHTTYPE_WARRIOR_SUMMON_SEED                  =   67108881; // api-27663057:3584
        public const int FIGHTTYPE_WARRIOR_MONSTERBEACON                =   67108874; // api-27663057:3585
        public const int FIGHTTYPE_WARRIOR_MOVEEFFECT                   =   67108875; // api-27663057:3586
        public const int FIGHTTYPE_WARRIOR_PHYSXENTITYEFFECT            =   67108876; // api-27663057:3587
        public const int FIGHTTYPE_WARRIOR_BARRIER                      =   67108877; // api-27663057:3588
        public const int FIGHTTYPE_WARRIOR_SCENEQUERY_ENTITYEFFECT      =   67108878; // api-27663057:3589
        public const int FIGHTTYPE_WARRIOR_NOPHYSMOVEEFFECT             =   67108879; // api-27663057:3590
        public const int FIGHTTYPE_WARRIOR_SUMMON_AIRFOLLOWEFFECT       =   67108882; // api-27663057:3591
        public const int FIGHTTYPE_WARRIOR_SUMMON_PHYAIRFOLLOWEFFECT   =   67108883; // api-27663057:3592
        public const int FIGHTTYPE_WARRIOR_SUMMON_JAVELIN               =   67108884; // api-27663057:3593
        public const int FIGHTTYPE_WARRIOR_SUMMON_GROUNDFOLLOW          =   67108885; // api-27663057:3594
        public const int FIGHTTYPE_WARRIOR_SUMMON_FIREDRAGON_POISONOUSFOG =   67108886; // api-27663057:3595
        public const int FIGHTTYPE_WARRIOR_SERVANT                      =    1048576; // api-27663057:3457
        public const int FIGHTTYPE_WARRIOR_MECH                         =    1048577; // api-27663057:3596
        public const int FIGHTTYPE_WARRIOR_PLANT                        =    1048578; // api-27663057:3597
        public const int FIGHTTYPE_WARRIOR_SPARE                        =    1048579; // api-27663057:3598
        public const int FIGHTTYPE_WARRIOR_DEVICE                       =    2097152; // api-27663057:3458
        public const int FIGHTTYPE_WARRIOR_DEVICE_POISON                =    2097153; // api-27663057:3599
        public const int FIGHTTYPE_WARRIOR_DEVICE_TURRET                =    2097154; // api-27663057:3600
        public const int FIGHTTYPE_WARRIOR_DEVICE_BARRIER               =    2097155; // api-27663057:3601
        public const int FIGHTTYPE_WARRIOR_DEVICE_BARRIER_DYNAMIC       =    2097156; // api-27663057:3602
        public const int FIGHTTYPE_WARRIOR_DEVICE_BARRIER_PART          =    2097407; // api-27663057:3603
        public const int FIGHTTYPE_WARRIOR_PET                          =    4194304; // api-27663057:3459
        public const int FIGHTTYPE_WARRIOR_PET_MINI                     =    4194305; // api-27663057:3643
        public const int FIGHTTYPE_WARRIOR_PET_MINICLONE                =    4194306; // api-27663057:3644
        public const int FIGHTTYPE_WARRIOR_PET_HEROSIDE                 =    4194307; // api-27663057:3645
        public const int FIGHTTYPE_NWARRIOR_NPC                         =   33554432; // api-27663057:3460
        public const int FIGHTTYPE_NWARRIOR_NPC_CAMPFIRE                =   33554443; // api-27663057:3655 篝火 (rest site, not an NPC to talk to)
        public const int FIGHTTYPE_NWARRIOR_NPC_ELEVATOR                =   33554445; // api-27663057:3657
        public const int FIGHTTYPE_NWARRIOR_NPC_CAR                     =   33554446; // api-27663057:3658 推车 (transport prop)
        public const int FIGHTTYPE_NWARRIOR_NPC_CANNON                  =   33554447; // api-27663057:3659 破盾弩炮
        public const int FIGHTTYPE_NWARRIOR_NPC_HOOKROPE                =   33554469; // api-27663057:3672 滑索

        // --- None — hero/teammates/masks/classifiers (never drawn) (28) ---
        public const int FIGHTTYPE_WARRIOR_HERO                         =  536870912; // api-27663057:3453
        public const int FIGHTTYPE_WARRIOR_FAKER_HERO                   =  536870913; // api-27663057:3462
        public const int FIGHTTYPE_WARRIOR_FAKER_TEAMER                 =  536870914; // api-27663057:3463
        public const int FIGHTTYPE_NWARRIOR_DROP                        =   16777216; // api-27663057:3461
        public const int FIGHTTYPE_MONSTER_TYPE_MASK                    =  134279168; // api-27663057:3501
        public const int FIGHTTYPE_MONSTER_CLASSIFY_MASK                =        255; // api-27663057:3505
        public const int FIGHTTYPE_MONSTER_CLASSIFY_DURABILITY          =         23; // api-27663057:3480
        public const int FIGHTTYPE_MONSTER_CLASSIFY_BADGER              =          1; // api-27663057:3506
        public const int FIGHTTYPE_MONSTER_CLASSIFY_SMANEAR             =          2; // api-27663057:3507
        public const int FIGHTTYPE_MONSTER_CLASSIFY_SMAFAR              =          3; // api-27663057:3508
        public const int FIGHTTYPE_MONSTER_CLASSIFY_MEDNEAR             =          4; // api-27663057:3509
        public const int FIGHTTYPE_MONSTER_CLASSIFY_MEDFAR              =          5; // api-27663057:3510
        public const int FIGHTTYPE_MONSTER_CLASSIFY_HEVNEAR             =          6; // api-27663057:3511
        public const int FIGHTTYPE_MONSTER_CLASSIFY_HEVFAR              =          7; // api-27663057:3512
        public const int FIGHTTYPE_MONSTER_CLASSIFY_THROW               =          8; // api-27663057:3513
        public const int FIGHTTYPE_MONSTER_CLASSIFY_SNIPE               =          9; // api-27663057:3514
        public const int FIGHTTYPE_MONSTER_CLASSIFY_MAGIC               =         10; // api-27663057:3515
        public const int FIGHTTYPE_MONSTER_CLASSIFY_FOOT                =         11; // api-27663057:3516
        public const int FIGHTTYPE_MONSTER_CLASSIFY_FLY                 =         12; // api-27663057:3517
        public const int FIGHTTYPE_MONSTER_CLASSIFY_BOSS                =         13; // api-27663057:3518
        public const int FIGHTTYPE_MONSTER_CLASSIFY_DART                =         15; // api-27663057:3519
        public const int FIGHTTYPE_MONSTER_CLASSIFY_BATTERY             =         16; // api-27663057:3520
        public const int FIGHTTYPE_MONSTER_CLASSIFY_PETROCHEMICAL       =         17; // api-27663057:3521
        public const int FIGHTTYPE_MONSTER_CLASSIFY_BOXMONSTER          =         18; // api-27663057:3522
        public const int FIGHTTYPE_MONSTER_CLASSIFY_LARGESUMMON         =         19; // api-27663057:3523
        public const int FIGHTTYPE_MONSTER_CLASSIFY_RIDE                =         20; // api-27663057:3524
        public const int FIGHTTYPE_MONSTER_CLASSIFY_CANNONFODDER        =         21; // api-27663057:3525
        public const int FIGHTTYPE_MONSTER_CLASSIFY_PART                =         22; // api-27663057:3526

        // ------------------------------------------------------------------------------------
        // Shape constants (NewPlayerObject.Shape / ItemObject.Shape values for ground items).
        // AUTO_PICK_DEFINE (api-27663057:36-51) is a SHAPE table. Drop_Define (api-27663057:1010-1016) is
        // NOT - it is keyed by ITEM SID (correction v0.23.0, docs/evidence/drop-categories-evidence.md 0.1/2.1): its
        // DropMedic = 5504 is SID 包子 while shape 5504 is 刀币掉落, and DropKey = 5505 is SID 钥匙 while
        // shape 5505 is 功能图纸掉落. The five SHAPE_DROP_* values below are kept because the v0.13 shape
        // table already used them and each of those shape ids is a ground item; they must NEVER be used to
        // classify a drop - that is DropKindOf's job (FightType first, shape only for the grenade split).
        // NOTE: the 2023 reference mods also used shapes 4406/4419/4427 (portal) — those
        // values do not exist anywhere in the current dump, so they are deliberately omitted.
        // ------------------------------------------------------------------------------------
        public const int SHAPE_DROP_BULLET                  =  5501; // Drop_Define.DropBullet = SID 5501 (小子弹包); shape 5501 = 子弹掉落
        public const int SHAPE_DROP_COIN                    =  5502; // Drop_Define.DropCoin = SID 5502 (铜币); shape 5502 = 金币掉落
        public const int SHAPE_DROP_RELIC                   =  5503; // Drop_Define.DropRelic = SID 5503 (遗物); no shape row [OPEN]
        public const int SHAPE_DROP_MEDIC                   =  5504; // Drop_Define.DropMedic = SID 5504 (包子); shape 5504 = 刀币掉落
        public const int SHAPE_DROP_KEY                     =  5505; // Drop_Define.DropKey = SID 5505 (钥匙); shape 5505 = 功能图纸掉落
        public const int SHAPE_AUTOPICK_SMALL               =  4502; // AUTO_PICK_DEFINE.SMALL — api-27663057:37
        public const int SHAPE_AUTOPICK_MEDIUM              =  4503; // AUTO_PICK_DEFINE.MEDIUM — api-27663057:38
        public const int SHAPE_AUTOPICK_SPECIAL             =  4504; // AUTO_PICK_DEFINE.SPECIAL — api-27663057:39
        public const int SHAPE_AUTOPICK_GRENADE             =  4508; // AUTO_PICK_DEFINE.Grenade — api-27663057:40
        public const int SHAPE_AUTOPICK_RELIFE_ITEM         =  5512; // AUTO_PICK_DEFINE.RelifeItem — api-27663057:41
        public const int SHAPE_AUTOPICK_HP_ITEM             =  5513; // AUTO_PICK_DEFINE.HPItem — api-27663057:42
        public const int SHAPE_AUTOPICK_CRYSTAL             =  5511; // AUTO_PICK_DEFINE.Crustal — api-27663057:43
        public const int SHAPE_AUTOPICK_EXP_BLUE            =  5516; // AUTO_PICK_DEFINE.Exp_Blue — api-27663057:44
        public const int SHAPE_AUTOPICK_EXP_PURPLE          =  5541; // AUTO_PICK_DEFINE.Exp_Purple — api-27663057:45
        public const int SHAPE_AUTOPICK_EXP_ORANGE          =  5542; // AUTO_PICK_DEFINE.Exp_Orange — api-27663057:46
        public const int SHAPE_AUTOPICK_DEVICE_ENERGY       =  5562; // AUTO_PICK_DEFINE.Device_Energy — api-27663057:47
        public const int SHAPE_AUTOPICK_SEASON5_CASH        =  7014; // AUTO_PICK_DEFINE.Season5_Cash — api-27663057:48
        public const int SHAPE_AUTOPICK_YKF_STANDARD_BLUE   =  4509; // AUTO_PICK_DEFINE.YKFStandard_Blue — api-27663057:49
        public const int SHAPE_AUTOPICK_YKF_SPECIAL_GOLD    =  4517; // AUTO_PICK_DEFINE.YKFSpecial_Gold — api-27663057:50

        // --- v0.22.0: NPC model shapes (docs/evidence/npc-entities-evidence.md 1.5, modeldata.json). These are the
        // `shape` values an OCNpcBase entity carries; the label override keys on them first, then on FightType.
        // Deliberately NO shape constant for RELICROLLBOX (4036 is [OPEN] and may be the sibling 抽奖商人).
        public const int SHAPE_NPC_PEDDLER            = 4003; // 商店 / ShopSaler (行脚商)
        public const int SHAPE_NPC_PEDDLER_DUCK       = 4046; // 行脚商NPC鸭子皮肤
        public const int SHAPE_NPC_BENEDICTION_3      = 4027; // 祝福使者 (灵佑使)
        public const int SHAPE_NPC_BENEDICTION_4      = 4033; // 四幕祝福使者 (灵佑使)
        public const int SHAPE_NPC_GSCASH_PEDDLER     = 4028; // 精魄商人 (奇货商)
        public const int SHAPE_NPC_WEAPON_VAULT       = 4037; // 神兵宝库
        public const int SHAPE_NPC_TASK_MASTER        = 4038; // 天降大任NPC (训练大师)
        public const int SHAPE_NPC_PET_MERCHANT       = 4041; // 妖灵商人
        public const int SHAPE_NPC_RELIC_RECYCLE      = 4042; // 秘卷重组
        public const int SHAPE_NPC_TALISMAN_MERCHANT  = 4043; // 令牌商人
        public const int SHAPE_NPC_FORTUNE_MERCHANT   = 4044; // S6骰子商人 (鸿运商人)
        public const int SHAPE_NPC_RUNE_MERCHANT      = 4045; // S7组件商人 (符石商人)
        public const int SHAPE_NPC_SOULJADE_MERCHANT  = 4047; // S8魂坠商人 (objsignal 1236 / modeldata 4047)
        public const int SHAPE_NPC_SMITH              = 5519; // 普通工匠
        public const int SHAPE_NPC_SMITH_BOSS         = 5520; // BOSS工匠

        // ------------------------------------------------------------------------------------
        // v0.22.0: pure NPC display-name lookup (Chinese + English fallback). Shape first (same FightType,
        // different NPC), then FightType. Empty string = no override (the caller falls back to the category
        // label / the item-data lookup). No Unity, no Il2Cpp, no config - EspTables stays pure data.
        // ------------------------------------------------------------------------------------
        /// <summary>Chinese name for an NPC entity; empty when this (fightType, shape) is not a known NPC.</summary>
        public static string NpcName(int fightType, int shape)
        {
            switch (shape)
            {
                case SHAPE_NPC_PEDDLER:
                case SHAPE_NPC_PEDDLER_DUCK:         return "行脚商";
                case SHAPE_NPC_SMITH:
                case SHAPE_NPC_SMITH_BOSS:           return "工匠";
                case SHAPE_NPC_BENEDICTION_3:
                case SHAPE_NPC_BENEDICTION_4:        return "灵佑使";
                case SHAPE_NPC_GSCASH_PEDDLER:       return "奇货商";
                case SHAPE_NPC_TASK_MASTER:          return "训练大师";
                case SHAPE_NPC_PET_MERCHANT:         return "妖灵商人";
                case SHAPE_NPC_TALISMAN_MERCHANT:    return "令牌商人";
                case SHAPE_NPC_FORTUNE_MERCHANT:     return "鸿运商人";
                case SHAPE_NPC_RUNE_MERCHANT:        return "符石商人";
                case SHAPE_NPC_SOULJADE_MERCHANT:    return "魂坠商人";
                case SHAPE_NPC_WEAPON_VAULT:         return "神兵宝库";
                case SHAPE_NPC_RELIC_RECYCLE:        return "秘卷重组";
                default: break;
            }
            switch (fightType)
            {
                case FIGHTTYPE_NWARRIOR_NPC_SHOP:         return "行脚商";
                case FIGHTTYPE_NWARRIOR_NPC_SMITH:        return "工匠";
                case FIGHTTYPE_NWARRIOR_NPC_BENEDICTION:  return "灵佑使";
                case FIGHTTYPE_NWARRIOR_NPC_GSCASHSHOP:   return "奇货商";
                case FIGHTTYPE_NWARRIOR_NPC_TASKNPC:      return "训练大师";
                case FIGHTTYPE_NWARRIOR_NPC_PETSHOP:      return "妖灵商人";
                case FIGHTTYPE_NWARRIOR_NPC_RELICROLLBOX: return "星光使";
                case FIGHTTYPE_NWARRIOR_NPC_WANDSHOP:     return "令牌商人";
                case FIGHTTYPE_NWARRIOR_NPC_DICESHOP:     return "鸿运商人";
                case FIGHTTYPE_NWARRIOR_NPC_S7SHOP:       return "符石商人";
                case FIGHTTYPE_NWARRIOR_NPC_S8SHOP:       return "魂坠商人";
                case FIGHTTYPE_NWARRIOR_NPC_S9SHOP:       return "S9赛季商人";
                case FIGHTTYPE_NWARRIOR_NPC_WEAPONSTORE:  return "神兵宝库";
                // v0.23.0: the seven members moved into Npc get a label too (docs/evidence/npc-ui-evidence.md 2.3).
                case FIGHTTYPE_NWARRIOR_NPC_REFRESH:      return "刷新NPC";
                case FIGHTTYPE_NWARRIOR_NPC_REFRESHEVENT: return "刷新事件";
                case FIGHTTYPE_NWARRIOR_NPC_RELIC:        return "秘卷商店";
                case FIGHTTYPE_NWARRIOR_NPC_RELICLOTTERY: return "抽奖商人";
                case FIGHTTYPE_NWARRIOR_NPC_ROOMCHALLENGE: return "房间挑战";
                case FIGHTTYPE_NWARRIOR_NPC_S8TASKNPC:    return "S8任务NPC";
                default: return string.Empty;
            }
        }

        /// <summary>English display name for an NPC entity.</summary>
        public static string NpcNameEn(int fightType, int shape)
        {
            switch (shape)
            {
                case SHAPE_NPC_PEDDLER:
                case SHAPE_NPC_PEDDLER_DUCK:         return "Peddler";
                case SHAPE_NPC_SMITH:
                case SHAPE_NPC_SMITH_BOSS:           return "Craftsman";
                case SHAPE_NPC_BENEDICTION_3:
                case SHAPE_NPC_BENEDICTION_4:        return "Spiritual Remnant";
                case SHAPE_NPC_GSCASH_PEDDLER:       return "Phantom Peddler";
                case SHAPE_NPC_TASK_MASTER:          return "Training Master";
                case SHAPE_NPC_PET_MERCHANT:         return "Spirit Merchant";
                case SHAPE_NPC_TALISMAN_MERCHANT:    return "Talisman Merchant";
                case SHAPE_NPC_FORTUNE_MERCHANT:     return "Fortune Merchant";
                case SHAPE_NPC_RUNE_MERCHANT:        return "Rune Stone Merchant";
                case SHAPE_NPC_SOULJADE_MERCHANT:    return "Soul Pendant Merchant";
                case SHAPE_NPC_WEAPON_VAULT:         return "Weapon Vault";
                case SHAPE_NPC_RELIC_RECYCLE:        return "Relic Recycle";
                default: break;
            }
            switch (fightType)
            {
                case FIGHTTYPE_NWARRIOR_NPC_SHOP:         return "Peddler";
                case FIGHTTYPE_NWARRIOR_NPC_SMITH:        return "Craftsman";
                case FIGHTTYPE_NWARRIOR_NPC_BENEDICTION:  return "Spiritual Remnant";
                case FIGHTTYPE_NWARRIOR_NPC_GSCASHSHOP:   return "Phantom Peddler";
                case FIGHTTYPE_NWARRIOR_NPC_TASKNPC:      return "Training Master";
                case FIGHTTYPE_NWARRIOR_NPC_PETSHOP:      return "Spirit Merchant";
                case FIGHTTYPE_NWARRIOR_NPC_RELICROLLBOX: return "Star Envoy";
                case FIGHTTYPE_NWARRIOR_NPC_WANDSHOP:     return "Talisman Merchant";
                case FIGHTTYPE_NWARRIOR_NPC_DICESHOP:     return "Fortune Merchant";
                case FIGHTTYPE_NWARRIOR_NPC_S7SHOP:       return "Rune Stone Merchant";
                case FIGHTTYPE_NWARRIOR_NPC_S8SHOP:       return "Soul Pendant Merchant";
                case FIGHTTYPE_NWARRIOR_NPC_S9SHOP:       return "S9 Season Merchant";
                case FIGHTTYPE_NWARRIOR_NPC_WEAPONSTORE:  return "Weapon Vault";
                // v0.23.0: the seven members moved into Npc (docs/evidence/npc-ui-evidence.md 2.3).
                case FIGHTTYPE_NWARRIOR_NPC_REFRESH:      return "Refresh NPC";
                case FIGHTTYPE_NWARRIOR_NPC_REFRESHEVENT: return "Refresh Event";
                case FIGHTTYPE_NWARRIOR_NPC_RELIC:        return "Relic Shop";
                case FIGHTTYPE_NWARRIOR_NPC_RELICLOTTERY: return "Lottery Merchant";
                case FIGHTTYPE_NWARRIOR_NPC_ROOMCHALLENGE: return "Room Challenge";
                case FIGHTTYPE_NWARRIOR_NPC_S8TASKNPC:    return "S8 Quest NPC";
                default: return string.Empty;
            }
        }

        // ------------------------------------------------------------------------------------
        // Classification.
        // ------------------------------------------------------------------------------------
        /// <summary>Maps a ServerDefine.FightType value to an ESP category. Pure, allocation-free.</summary>
        public static EspCategory Classify(int fightType)
        {
            switch (fightType)
            {

                // Enemy
                case FIGHTTYPE_WARRIOR_MONSTER:
                case FIGHTTYPE_WARRIOR_NORMAL:
                case FIGHTTYPE_WARRIOR_ELITE:
                case FIGHTTYPE_WARRIOR_BOSS:
                case FIGHTTYPE_WARRIOR_NORBADGER:
                case FIGHTTYPE_WARRIOR_NORSMANEAR:
                case FIGHTTYPE_WARRIOR_NORSMAFAR:
                case FIGHTTYPE_WARRIOR_NORMEDNEAR:
                case FIGHTTYPE_WARRIOR_NORMEDFAR:
                case FIGHTTYPE_WARRIOR_NORHEVNEAR:
                case FIGHTTYPE_WARRIOR_NORHEVFAR:
                case FIGHTTYPE_WARRIOR_NORTHROW:
                case FIGHTTYPE_WARRIOR_NORSNIPE:
                case FIGHTTYPE_WARRIOR_NORMAGIC:
                case FIGHTTYPE_WARRIOR_NORFOOT:
                case FIGHTTYPE_WARRIOR_NORFLY:
                case FIGHTTYPE_WARRIOR_NORDART:
                case FIGHTTYPE_WARRIOR_NORBATTERY:
                case FIGHTTYPE_WARRIOR_NORPETRO:
                case FIGHTTYPE_WARRIOR_NORLARGESUMMON:
                case FIGHTTYPE_WARRIOR_NORRIDE:
                case FIGHTTYPE_WARRIOR_NORCANNONFODDER:
                case FIGHTTYPE_WARRIOR_NORPART:
                case FIGHTTYPE_WARRIOR_NODURABILITY:
                case FIGHTTYPE_WARRIOR_ELIBADGER:
                case FIGHTTYPE_WARRIOR_ELISMANEAR:
                case FIGHTTYPE_WARRIOR_ELISMAFAR:
                case FIGHTTYPE_WARRIOR_ELIMEDNEAR:
                case FIGHTTYPE_WARRIOR_ELIMEDFAR:
                case FIGHTTYPE_WARRIOR_ELIHEVNEAR:
                case FIGHTTYPE_WARRIOR_ELIHEVFAR:
                case FIGHTTYPE_WARRIOR_ELITHROW:
                case FIGHTTYPE_WARRIOR_ELISNIPE:
                case FIGHTTYPE_WARRIOR_ELIMAGIC:
                case FIGHTTYPE_WARRIOR_ELIFOOT:
                case FIGHTTYPE_WARRIOR_ELIDART:
                case FIGHTTYPE_WARRIOR_ELIBATTERY:
                case FIGHTTYPE_WARRIOR_ELIPETRO:
                case FIGHTTYPE_WARRIOR_ELIRIDE:
                case FIGHTTYPE_WARRIOR_ELICANNONFODDER:
                case FIGHTTYPE_WARRIOR_ELIPART:
                case FIGHTTYPE_WARRIOR_BOSSSTAT:
                case FIGHTTYPE_WARRIOR_BOSSDM:
                case FIGHTTYPE_WARRIOR_BOSSCANNON:
                    return EspCategory.Enemy;
                // Chest - containers only (boxes / golden cups / the ambiguous EVENT model).
                case FIGHTTYPE_NWARRIOR_NPC_ITEMBOX:
                case FIGHTTYPE_NWARRIOR_NPC_PASSBOX:
                case FIGHTTYPE_NWARRIOR_NPC_LOCKEDBOX:
                case FIGHTTYPE_NWARRIOR_NPC_MAGICBOX:
                case FIGHTTYPE_NWARRIOR_NPC_EVENT:
                case FIGHTTYPE_NWARRIOR_NPC_INITBOX:
                case FIGHTTYPE_NWARRIOR_NPC_GOLDENCUP:
                case FIGHTTYPE_NWARRIOR_NPC_LIMITGOLDENCUP:
                case FIGHTTYPE_NWARRIOR_NPC_RAREGOLDENCUP:
                case FIGHTTYPE_NWARRIOR_NPC_EXCHANGEGOLDENCUP:
                    return EspCategory.Chest;
                // Npc (v0.23.0) - EVERY interactive NPC entity, not only the shops: the 19 settled members of
                // docs/evidence/npc-ui-evidence.md 2.2 (Chest 10 / Portal 3 / Other 6 keep the rest).
                case FIGHTTYPE_NWARRIOR_NPC_SHOP:
                case FIGHTTYPE_NWARRIOR_NPC_SMITH:
                case FIGHTTYPE_NWARRIOR_NPC_REFRESH:
                case FIGHTTYPE_NWARRIOR_NPC_BENEDICTION:
                case FIGHTTYPE_NWARRIOR_NPC_GSCASHSHOP:
                case FIGHTTYPE_NWARRIOR_NPC_RELIC:
                case FIGHTTYPE_NWARRIOR_NPC_WEAPONSTORE:
                case FIGHTTYPE_NWARRIOR_NPC_TASKNPC:
                case FIGHTTYPE_NWARRIOR_NPC_PETSHOP:
                case FIGHTTYPE_NWARRIOR_NPC_RELICROLLBOX:
                case FIGHTTYPE_NWARRIOR_NPC_RELICLOTTERY:
                case FIGHTTYPE_NWARRIOR_NPC_WANDSHOP:
                case FIGHTTYPE_NWARRIOR_NPC_DICESHOP:
                case FIGHTTYPE_NWARRIOR_NPC_S7SHOP:
                case FIGHTTYPE_NWARRIOR_NPC_S8SHOP:
                case FIGHTTYPE_NWARRIOR_NPC_S8TASKNPC:
                case FIGHTTYPE_NWARRIOR_NPC_REFRESHEVENT:
                case FIGHTTYPE_NWARRIOR_NPC_S9SHOP:
                case FIGHTTYPE_NWARRIOR_NPC_ROOMCHALLENGE:
                    return EspCategory.Npc;
                // Drop
                case FIGHTTYPE_NWARRIOR_DROP_EQUIP:
                case FIGHTTYPE_NWARRIOR_DROP_DRUG:
                case FIGHTTYPE_NWARRIOR_DROP_BULLET:
                case FIGHTTYPE_NWARRIOR_DROP_CASH:
                case FIGHTTYPE_NWARRIOR_DROP_RELIC:
                case FIGHTTYPE_NWARRIOR_DROP_TRIGGER:
                case FIGHTTYPE_NWARRIOR_DROP_KEY:
                case FIGHTTYPE_NWARRIOR_DROP_GRAPHPAPER:
                case FIGHTTYPE_NWARRIOR_DROP_GSCASH:
                case FIGHTTYPE_NWARRIOR_DROP_KEYITEM:
                case FIGHTTYPE_NWARRIOR_DROP_RELIC_CURSE:
                case FIGHTTYPE_NWARRIOR_DROP_TREASURE_DEAD:
                case FIGHTTYPE_NWARRIOR_DROP_DEMON:
                case FIGHTTYPE_NWARRIOR_DROP_RELIFE:
                case FIGHTTYPE_NWARRIOR_DROP_RAREITEM:
                case FIGHTTYPE_NWARRIOR_DROP_AXE:
                case FIGHTTYPE_NWARRIOR_DROP_ENCHANTING_BULLET:
                case FIGHTTYPE_NWARRIOR_DROP_MAGIC_POWER:
                case FIGHTTYPE_NWARRIOR_DROP_INKBEAD:
                case FIGHTTYPE_NWARRIOR_DROP_DEVICECOMP:
                case FIGHTTYPE_NWARRIOR_DROP_PETEGG:
                case FIGHTTYPE_NWARRIOR_DROP_RELIC_BLANK:
                case FIGHTTYPE_NWARRIOR_DROP_RELIC_MYSTERY:
                case FIGHTTYPE_NWARRIOR_DROP_MAGIC_WAND:
                case FIGHTTYPE_NWARRIOR_DROP_WANDCOMP:
                case FIGHTTYPE_NWARRIOR_DROP_DICE:
                case FIGHTTYPE_NWARRIOR_DROP_DICESELECTIONPACKET:
                case FIGHTTYPE_NWARRIOR_DROP_S7MODULE:
                case FIGHTTYPE_NWARRIOR_DROP_S7CRYSTAL:
                case FIGHTTYPE_NWARRIOR_DROP_SUMMONSOUL:
                case FIGHTTYPE_NWARRIOR_DROP_S8THIRDITEM:
                case FIGHTTYPE_NWARRIOR_DROP_S8GEMITEM:
                case FIGHTTYPE_NWARRIOR_DROP_DOG_MEDAL:
                case FIGHTTYPE_NWARRIOR_DROP_S9TALISMAN:
                case FIGHTTYPE_NWARRIOR_DROP_S9_SEAL:
                case FIGHTTYPE_NWARRIOR_DROP_S9SEAL_CHOOSE:
                case FIGHTTYPE_NWARRIOR_DROP_FAKEECOMMON:
                case FIGHTTYPE_NWARRIOR_DROP_FAKEERELIC:
                case FIGHTTYPE_NWARRIOR_DROP_FAKEEQUIP:
                    return EspCategory.Drop;
                // Portal
                case FIGHTTYPE_NWARRIOR_NPC_TRANSFER:
                case FIGHTTYPE_NWARRIOR_NPC_TRANSFERPOS:
                case FIGHTTYPE_NWARRIOR_NPC_CONNECTTRANSFER:
                    return EspCategory.Portal;
                // Other
                case FIGHTTYPE_WARRIOR_BUILD:
                case FIGHTTYPE_WARRIOR_BUILD_TRAP:
                case FIGHTTYPE_WARRIOR_OBSTACLE:
                case FIGHTTYPE_WARRIOR_OBSTACLE_NORMAL:
                case FIGHTTYPE_WARRIOR_OBSTACLE_CTRLGATE:
                case FIGHTTYPE_WARRIOR_OBSTACLE_BUNKER:
                case FIGHTTYPE_WARRIOR_OBSTACLE_VICCTRL:
                case FIGHTTYPE_WARRIOR_OBSTACLE_SIMCTRL:
                case FIGHTTYPE_WARRIOR_OBSTACLE_TRANGATE:
                case FIGHTTYPE_WARRIOR_OBSTACLE_STATICTRAN:
                case FIGHTTYPE_WARRIOR_OBSTACLE_SLIDEDOOR:
                case FIGHTTYPE_WARRIOR_OBSTACLE_HINDER:
                case FIGHTTYPE_WARRIOR_TRAP_NORMAL:
                case FIGHTTYPE_WARRIOR_TRAP_STONE:
                case FIGHTTYPE_WARRIOR_TRAP_UPSTONE:
                case FIGHTTYPE_WARRIOR_TRAP_ROTATEPILLAR:
                case FIGHTTYPE_WARRIOR_TRAP_VENT:
                case FIGHTTYPE_WARRIOR_TRAP_MOVEPLANE:
                case FIGHTTYPE_WARRIOR_TRAP_FAKERPLANK:
                case FIGHTTYPE_WARRIOR_TRAP_THUNDERBUCKET:
                case FIGHTTYPE_WARRIOR_AIRWALL_PHY:
                case FIGHTTYPE_WARRIOR_STONEPILLAR:
                case FIGHTTYPE_WARRIOR_PERFORM_BUILD:
                case FIGHTTYPE_WARRIOR_LUOHOU_PILLAR:
                case FIGHTTYPE_WARRIOR_FANGJIANBEI:
                case FIGHTTYPE_WARRIOR_MONSTERBUILD:
                case FIGHTTYPE_WARRIOR_GEYSER:
                case FIGHTTYPE_WARRIOR_MONSTERHINDER:
                case FIGHTTYPE_WARRIOR_MONSTERNOPHYRHINDER:
                case FIGHTTYPE_WARRIOR_MOVEBUILD:
                case FIGHTTYPE_WARRIOR_SPECIAL:
                case FIGHTTYPE_WARRIOR_PROTEGE:
                case FIGHTTYPE_WARRIOR_PROTEGE_NORMAL:
                case FIGHTTYPE_WARRIOR_SUMMON:
                case FIGHTTYPE_WARRIOR_GRENADE:
                case FIGHTTYPE_WARRIOR_ENTITYEFFECT:
                case FIGHTTYPE_WARRIOR_PERFORM:
                case FIGHTTYPE_WARRIOR_SUMMONBUILD:
                case FIGHTTYPE_WARRIOR_CIRCLE:
                case FIGHTTYPE_WARRIOR_BODYPART:
                case FIGHTTYPE_WARRIOR_INKWALL:
                case FIGHTTYPE_WARRIOR_BEACON:
                case FIGHTTYPE_WARRIOR_INCUBATOR:
                case FIGHTTYPE_WARRIOR_SUMMON_BARRIER:
                case FIGHTTYPE_WARRIOR_SUMMON_SEED:
                case FIGHTTYPE_WARRIOR_MONSTERBEACON:
                case FIGHTTYPE_WARRIOR_MOVEEFFECT:
                case FIGHTTYPE_WARRIOR_PHYSXENTITYEFFECT:
                case FIGHTTYPE_WARRIOR_BARRIER:
                case FIGHTTYPE_WARRIOR_SCENEQUERY_ENTITYEFFECT:
                case FIGHTTYPE_WARRIOR_NOPHYSMOVEEFFECT:
                case FIGHTTYPE_WARRIOR_SUMMON_AIRFOLLOWEFFECT:
                case FIGHTTYPE_WARRIOR_SUMMON_PHYAIRFOLLOWEFFECT:
                case FIGHTTYPE_WARRIOR_SUMMON_JAVELIN:
                case FIGHTTYPE_WARRIOR_SUMMON_GROUNDFOLLOW:
                case FIGHTTYPE_WARRIOR_SUMMON_FIREDRAGON_POISONOUSFOG:
                case FIGHTTYPE_WARRIOR_SERVANT:
                case FIGHTTYPE_WARRIOR_MECH:
                case FIGHTTYPE_WARRIOR_PLANT:
                case FIGHTTYPE_WARRIOR_SPARE:
                case FIGHTTYPE_WARRIOR_DEVICE:
                case FIGHTTYPE_WARRIOR_DEVICE_POISON:
                case FIGHTTYPE_WARRIOR_DEVICE_TURRET:
                case FIGHTTYPE_WARRIOR_DEVICE_BARRIER:
                case FIGHTTYPE_WARRIOR_DEVICE_BARRIER_DYNAMIC:
                case FIGHTTYPE_WARRIOR_DEVICE_BARRIER_PART:
                case FIGHTTYPE_WARRIOR_PET:
                case FIGHTTYPE_WARRIOR_PET_MINI:
                case FIGHTTYPE_WARRIOR_PET_MINICLONE:
                case FIGHTTYPE_WARRIOR_PET_HEROSIDE:
                case FIGHTTYPE_NWARRIOR_NPC:
                case FIGHTTYPE_NWARRIOR_NPC_CAMPFIRE:
                case FIGHTTYPE_NWARRIOR_NPC_ELEVATOR:
                case FIGHTTYPE_NWARRIOR_NPC_CAR:
                case FIGHTTYPE_NWARRIOR_NPC_CANNON:
                case FIGHTTYPE_NWARRIOR_NPC_HOOKROPE:
                    return EspCategory.Other;
                // None
                case FIGHTTYPE_WARRIOR_HERO:
                case FIGHTTYPE_WARRIOR_FAKER_HERO:
                case FIGHTTYPE_WARRIOR_FAKER_TEAMER:
                case FIGHTTYPE_NWARRIOR_DROP:
                case FIGHTTYPE_MONSTER_TYPE_MASK:
                case FIGHTTYPE_MONSTER_CLASSIFY_MASK:
                case FIGHTTYPE_MONSTER_CLASSIFY_DURABILITY:
                case FIGHTTYPE_MONSTER_CLASSIFY_BADGER:
                case FIGHTTYPE_MONSTER_CLASSIFY_SMANEAR:
                case FIGHTTYPE_MONSTER_CLASSIFY_SMAFAR:
                case FIGHTTYPE_MONSTER_CLASSIFY_MEDNEAR:
                case FIGHTTYPE_MONSTER_CLASSIFY_MEDFAR:
                case FIGHTTYPE_MONSTER_CLASSIFY_HEVNEAR:
                case FIGHTTYPE_MONSTER_CLASSIFY_HEVFAR:
                case FIGHTTYPE_MONSTER_CLASSIFY_THROW:
                case FIGHTTYPE_MONSTER_CLASSIFY_SNIPE:
                case FIGHTTYPE_MONSTER_CLASSIFY_MAGIC:
                case FIGHTTYPE_MONSTER_CLASSIFY_FOOT:
                case FIGHTTYPE_MONSTER_CLASSIFY_FLY:
                case FIGHTTYPE_MONSTER_CLASSIFY_BOSS:
                case FIGHTTYPE_MONSTER_CLASSIFY_DART:
                case FIGHTTYPE_MONSTER_CLASSIFY_BATTERY:
                case FIGHTTYPE_MONSTER_CLASSIFY_PETROCHEMICAL:
                case FIGHTTYPE_MONSTER_CLASSIFY_BOXMONSTER:
                case FIGHTTYPE_MONSTER_CLASSIFY_LARGESUMMON:
                case FIGHTTYPE_MONSTER_CLASSIFY_RIDE:
                case FIGHTTYPE_MONSTER_CLASSIFY_CANNONFODDER:
                case FIGHTTYPE_MONSTER_CLASSIFY_PART:
                    return EspCategory.None;
                default:
                    // Family fallbacks for values not enumerated above (new build additions / mixed classify bits).
                    if ((fightType & 0x0F000000) == FIGHTTYPE_WARRIOR_MONSTER) return EspCategory.Enemy;  // monster family
                    if ((fightType & 0x0F000000) == FIGHTTYPE_NWARRIOR_DROP) return EspCategory.Drop;      // drop family
                    if ((fightType & 0x0F000000) == FIGHTTYPE_NWARRIOR_NPC) return EspCategory.Other;     // npc family (unclassified subtype)
                    return EspCategory.None;
            }
        }

        /// <summary>Chinese short label for the overlay (empty for None).</summary>
        public static string DefaultLabel(int fightType) => DefaultLabel(Classify(fightType));

        /// <summary>
        /// v0.13.3: Chinese short label for an ALREADY-RESOLVED category. The entity-level label must use
        /// this, not <see cref="DefaultLabel(int)"/>: the vault door's FightType (268435713) classifies as
        /// Other, so the overlay drew the orange vault box but labelled it 其他.
        /// </summary>
        public static string DefaultLabel(EspCategory cat)
        {
            switch (cat)
            {
                case EspCategory.Enemy: return "敌人";
                case EspCategory.Chest: return "宝箱";
                case EspCategory.Drop: return "掉落";
                case EspCategory.Portal: return "传送门";
                case EspCategory.Other: return "其他";
                case EspCategory.Vault: return "金库";
                case EspCategory.Npc: return "人物";   // v0.22.0: fallback when NpcName has no row
                default: return string.Empty;
            }
        }

        /// <summary>English fallback label (empty for None).</summary>
        public static string DefaultLabelEn(int fightType) => DefaultLabelEn(Classify(fightType));

        /// <summary>v0.13.3: English fallback label for an already-resolved category.</summary>
        public static string DefaultLabelEn(EspCategory cat)
        {
            switch (cat)
            {
                case EspCategory.Enemy: return "Enemy";
                case EspCategory.Chest: return "Chest";
                case EspCategory.Drop: return "Drop";
                case EspCategory.Portal: return "Portal";
                case EspCategory.Other: return "Other";
                case EspCategory.Vault: return "Vault";
                case EspCategory.Npc: return "NPC";
                default: return string.Empty;
            }
        }

        public static bool IsChest(int fightType) { return Classify(fightType) == EspCategory.Chest; }
        public static bool IsDrop(int fightType) { return Classify(fightType) == EspCategory.Drop; }
        /// <summary>v0.13.3: the 金库 / vault - the mapping is settled by live VAULT_PROBE lines
        /// (see the SHAPE_VAULT_DOOR_* consts); the probe remains available for confirmation.</summary>
        public static bool IsVault(int fightType) { return Classify(fightType) == EspCategory.Vault; }

        // ------------------------------------------------------------------------------------
        // v0.23.0: drop sub-kind (docs/evidence/drop-categories-evidence.md 4). PURE: int/string only, no Unity, no
        // Il2Cpp, no config, no allocation. This is a REFINEMENT of EspCategory.Drop - Classify() still returns
        // Drop for every member, so the colour, the drops= count and the family fallback are unchanged.
        // ------------------------------------------------------------------------------------
        /// <summary>
        /// v0.23.0: maps a drop entity (FightType, Shape) to its user-facing group. Shape is REQUIRED only for
        /// NWARRIOR_DROP_BULLET: 4508 is the grenade/throwable model, every other bullet shape is ammo
        /// (docs/evidence/drop-categories-evidence.md 0.1 / 2.2 / 2.3). Never pass the SID here - it is a different
        /// id space (SID 5504 = 包子, shape 5504 = 刀币掉落).
        /// </summary>
        public static DropKind DropKindOf(int fightType, int shape)
        {
            switch (fightType)
            {
                // 武器
                case FIGHTTYPE_NWARRIOR_DROP_EQUIP:
                case FIGHTTYPE_NWARRIOR_DROP_AXE:
                case FIGHTTYPE_NWARRIOR_DROP_MAGIC_WAND:
                case FIGHTTYPE_NWARRIOR_DROP_WANDCOMP:
                    return DropKind.Weapon;

                // 弹药 vs 手雷/投掷: the only shape-dependent split. 4517 is Duckov SPECIAL AMMO despite the
                // bulletdata table calling its SID 手雷 - do not add it to the grenade check.
                case FIGHTTYPE_NWARRIOR_DROP_BULLET:
                    return shape == SHAPE_AUTOPICK_GRENADE ? DropKind.Throwable : DropKind.Ammo;
                case FIGHTTYPE_NWARRIOR_DROP_ENCHANTING_BULLET:
                    return DropKind.Ammo;

                // 药品/食物 (TRIGGER is 包子 at shape 5513; shape 4508 still routes to Throwable in case a live
                // probe shows the grenade rides TRIGGER instead of BULLET - docs/evidence/drop-categories-evidence.md 8)
                case FIGHTTYPE_NWARRIOR_DROP_DRUG:
                    return DropKind.Consumable;
                case FIGHTTYPE_NWARRIOR_DROP_TRIGGER:
                    return shape == SHAPE_AUTOPICK_GRENADE ? DropKind.Throwable : DropKind.Consumable;

                // 金币/精魄
                case FIGHTTYPE_NWARRIOR_DROP_CASH:
                case FIGHTTYPE_NWARRIOR_DROP_GSCASH:
                    return DropKind.Currency;

                // 秘卷/遗物
                case FIGHTTYPE_NWARRIOR_DROP_RELIC:
                case FIGHTTYPE_NWARRIOR_DROP_RELIC_CURSE:
                case FIGHTTYPE_NWARRIOR_DROP_RELIC_BLANK:
                case FIGHTTYPE_NWARRIOR_DROP_RELIC_MYSTERY:
                    return DropKind.Relic;

                // 钥匙/任务
                case FIGHTTYPE_NWARRIOR_DROP_KEY:
                case FIGHTTYPE_NWARRIOR_DROP_KEYITEM:
                    return DropKind.KeyQuest;

                // 图纸/材料
                case FIGHTTYPE_NWARRIOR_DROP_GRAPHPAPER:
                case FIGHTTYPE_NWARRIOR_DROP_MAGIC_POWER:
                case FIGHTTYPE_NWARRIOR_DROP_INKBEAD:
                case FIGHTTYPE_NWARRIOR_DROP_DEVICECOMP:
                case FIGHTTYPE_NWARRIOR_DROP_PETEGG:
                case FIGHTTYPE_NWARRIOR_DROP_DOG_MEDAL:
                    return DropKind.Material;

                // 赛季物品
                case FIGHTTYPE_NWARRIOR_DROP_DICE:
                case FIGHTTYPE_NWARRIOR_DROP_DICESELECTIONPACKET:
                case FIGHTTYPE_NWARRIOR_DROP_S7MODULE:
                case FIGHTTYPE_NWARRIOR_DROP_S7CRYSTAL:
                case FIGHTTYPE_NWARRIOR_DROP_S8THIRDITEM:
                case FIGHTTYPE_NWARRIOR_DROP_S8GEMITEM:
                case FIGHTTYPE_NWARRIOR_DROP_S9TALISMAN:
                case FIGHTTYPE_NWARRIOR_DROP_S9_SEAL:
                case FIGHTTYPE_NWARRIOR_DROP_S9SEAL_CHOOSE:
                    return DropKind.Season;

                // 复活
                case FIGHTTYPE_NWARRIOR_DROP_RELIFE:
                    return DropKind.Revive;

                // 宝藏/特殊
                case FIGHTTYPE_NWARRIOR_DROP_TREASURE_DEAD:
                case FIGHTTYPE_NWARRIOR_DROP_DEMON:
                case FIGHTTYPE_NWARRIOR_DROP_RAREITEM:
                case FIGHTTYPE_NWARRIOR_DROP_FAKEECOMMON:
                case FIGHTTYPE_NWARRIOR_DROP_FAKEERELIC:
                case FIGHTTYPE_NWARRIOR_DROP_FAKEEQUIP:
                    return DropKind.Special;

                // 未知掉落 (SUMMONSOUL + future build additions)
                case FIGHTTYPE_NWARRIOR_DROP_SUMMONSOUL:
                    return DropKind.Unknown;

                default:
                    // Preserve the existing family fallback: a future NWARRIOR_DROP_* member is still a drop,
                    // just not yet assigned to a group. Never return None here - that would silently hide it.
                    if ((fightType & 0x0F000000) == FIGHTTYPE_NWARRIOR_DROP) return DropKind.Unknown;
                    return DropKind.None;
            }
        }

        /// <summary>Chinese group label, used when a drop's item name cannot be resolved.</summary>
        public static string DropKindLabel(DropKind k)
        {
            switch (k)
            {
                case DropKind.Weapon: return "武器";
                case DropKind.Ammo: return "弹药";
                case DropKind.Throwable: return "手雷/投掷";
                case DropKind.Consumable: return "药品/食物";
                case DropKind.Currency: return "金币/精魄";
                case DropKind.Relic: return "秘卷/遗物";
                case DropKind.KeyQuest: return "钥匙/任务";
                case DropKind.Material: return "图纸/材料";
                case DropKind.Season: return "赛季物品";
                case DropKind.Revive: return "复活";
                case DropKind.Special: return "宝藏/特殊";
                case DropKind.Unknown: return "未知掉落";
                default: return string.Empty;
            }
        }

        /// <summary>English group label for an unidentified drop.</summary>
        public static string DropKindLabelEn(DropKind k)
        {
            switch (k)
            {
                case DropKind.Weapon: return "Weapon";
                case DropKind.Ammo: return "Ammo";
                case DropKind.Throwable: return "Throwable";
                case DropKind.Consumable: return "Consumable";
                case DropKind.Currency: return "Currency";
                case DropKind.Relic: return "Relic";
                case DropKind.KeyQuest: return "Key/Quest";
                case DropKind.Material: return "Material";
                case DropKind.Season: return "Season";
                case DropKind.Revive: return "Revive";
                case DropKind.Special: return "Special";
                case DropKind.Unknown: return "Unknown";
                default: return string.Empty;
            }
        }

        /// <summary>
        /// Classifies a ground-item Shape (NewPlayerObject.Shape / ItemObject.Shape).
        /// Only dump-verified shapes are listed (AUTO_PICK_DEFINE + the legacy SHAPE_DROP_* ids, which are SID
        /// values that happen to be ground-item shapes too - see the Drop_Define correction above), plus the
        /// 金库 (vault) DOOR shapes from live evidence (see the SHAPE_VAULT_DOOR_* consts); everything else is
        /// None.
        /// </summary>
        // v0.13.1: the 金库 (vault) door/crack. The shape is the discriminator because the FightType of a static
        // obstacle is meaningless.
        // v0.18.0: the set is the DOOR set {4406, 4419, 4427, 4430}. Two ids were REMOVED after
        // docs/evidence/vault-shapes-evidence.md 2.1 settled their identity:
        //   * 1001 (the old SHAPE_VAULT_CRACK) is the LOCAL HERO'S OWN OBJECT - FightType 536870912
        //     (WARRIOR_HERO) at a constant 1.7 m from the camera for 25 s while the player moved, and the
        //     same object id the FIRE_PROBE reports as the controlled hero; keeping it painted a 金库 box on
        //     the player.
        //   * 4107 is the ordinary ground jars/pots (the most common Other scenery entity in every level).
        public const int SHAPE_VAULT_DOOR_4406 = 4406;   // VAULT_PROBE: ft=268435713 shape=4406 name='268437732' (level 1110203), user-confirmed 金库
        public const int SHAPE_VAULT_DOOR_4419 = 4419;   // 2023 ref mods (docs/evidence/ref-inventory.md): 秘境 door, other acts [OPEN]
        public const int SHAPE_VAULT_DOOR_4427 = 4427;   // 2023 ref mods: 秘境 door, other acts [OPEN]
        public const int SHAPE_VAULT_DOOR_4430 = 4430;   // 2023 QHMod (docs/evidence/ref-inventory.md): 秘境 door, other acts [OPEN]

        /// <summary>v0.13.1: the entity classification the ESP uses: FightType first, then - when that yields
        /// nothing useful - a SPECIFIC shape (the vault crack is a FightType=WARRIOR_HERO obstacle).</summary>
        public static EspCategory ClassifyEntity(int fightType, int shape)
        {
            // v0.13.2: the VAULT shapes take PRECEDENCE over the FightType. The crack/秘境 door reports a
            // TRANSFER (Portal) FightType once it is opened - the user saw 传送门 - so the shape must win.
            var vs = ClassifyShape(shape);
            if (vs == EspCategory.Vault) return EspCategory.Vault;
            var c = Classify(fightType);
            if (c == EspCategory.None || c == EspCategory.Other)
            {
                if (vs != EspCategory.None) return vs;
            }
            return c;
        }

        /// <summary>v0.18.0: is this shape a 金库 (vault) DOOR shape? PURE mapping - the shape is the
        /// discriminator, and the policy lives in the plugin layer (Settings.VaultShapeEnabled, which accepts the
        /// same door set {4406, 4419, 4427, 4430}), so EspTables stays pure data with no config dependency and
        /// remains standalone-compilable. Kept for documentation.</summary>
        public static bool IsVaultShape(int shape)
        {
            switch (shape)
            {
                case SHAPE_VAULT_DOOR_4406:
                case SHAPE_VAULT_DOOR_4419:
                case SHAPE_VAULT_DOOR_4427:
                case SHAPE_VAULT_DOOR_4430:
                    return true;
                default:
                    return false;
            }
        }

        public static EspCategory ClassifyShape(int shape)
        {
            switch (shape)
            {
                // v0.13.1/0.13.2/0.13.3: the 金库 (vault) DOOR shapes - see the SHAPE_VAULT_DOOR_* consts.
                // v0.18.0: the shape is the discriminator; which shape is actually TREATED as 金库 is decided by
                // the plugin layer (Settings.VaultShapeEnabled, which accepts the door set {4406,4419,4427,4430});
                // 1001 (the local hero's own object) and 4107 (ground jars) are deliberately NOT vault shapes -
                // docs/evidence/vault-shapes-evidence.md 2.1 - this function is PURE DATA.
                case SHAPE_VAULT_DOOR_4406:
                case SHAPE_VAULT_DOOR_4419:
                case SHAPE_VAULT_DOOR_4427:
                case SHAPE_VAULT_DOOR_4430:
                    return EspCategory.Vault;

                case SHAPE_DROP_BULLET:
                case SHAPE_DROP_COIN:
                case SHAPE_DROP_RELIC:
                case SHAPE_DROP_MEDIC:
                case SHAPE_DROP_KEY:
                case SHAPE_AUTOPICK_SMALL:
                case SHAPE_AUTOPICK_MEDIUM:
                case SHAPE_AUTOPICK_SPECIAL:
                case SHAPE_AUTOPICK_GRENADE:
                case SHAPE_AUTOPICK_RELIFE_ITEM:
                case SHAPE_AUTOPICK_HP_ITEM:
                case SHAPE_AUTOPICK_CRYSTAL:
                case SHAPE_AUTOPICK_EXP_BLUE:
                case SHAPE_AUTOPICK_EXP_PURPLE:
                case SHAPE_AUTOPICK_EXP_ORANGE:
                case SHAPE_AUTOPICK_DEVICE_ENERGY:
                case SHAPE_AUTOPICK_SEASON5_CASH:
                case SHAPE_AUTOPICK_YKF_STANDARD_BLUE:
                case SHAPE_AUTOPICK_YKF_SPECIAL_GOLD:
                    return EspCategory.Drop;
                default:
                    return EspCategory.None;
            }
        }
    }
}
