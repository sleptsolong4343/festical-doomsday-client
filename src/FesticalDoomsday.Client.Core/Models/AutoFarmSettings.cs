namespace FesticalDoomsday.Client.Models;

/// <summary>
/// One march of the Auto Farm plan: which resource it gathers and any manually
/// pinned heroes. The backend chooses automatic heroes and the full troop load.
/// </summary>
public sealed class AutoFarmSlotPlan
{
    public bool Enabled { get; set; } = true;

    /// <summary>The game's resource type: 1 food, 2 wood, 3 steel, 4 oil.</summary>
    public uint Resource { get; set; } = 1;

    /// <summary>Random mode: every march picks its resource from the ones the account can gather.</summary>
    public bool RandomResource { get; set; }

    /// <summary>The level of the farm this slot goes to; 0 means "same as the castle".</summary>
    public uint NodeLevel { get; set; }

    /// <summary>The selected leader, or 0 to choose a gathering hero automatically.</summary>
    public ulong Hero1 { get; set; }

    /// <summary>The selected assistant, or 0 to choose automatically.</summary>
    public ulong Hero2 { get; set; }

    /// <summary>The vehicle of the march; 0 means automatic composition.</summary>
    public uint VehicleId { get; set; }

    public uint TroopId { get; set; }

    public ulong TroopCount { get; set; }

    /// <summary>Legacy persisted target; Auto Farm now always fills the calculated march capacity.</summary>
    public int TargetPercent { get; set; } = 100;

    public void ClearFormation()
    {
        Hero1 = 0;
        Hero2 = 0;
        VehicleId = 0;
        TroopId = 0;
        TroopCount = 0;
    }
}

/// <summary>
/// The Auto Farm plan of one account: the plan switch, the castle the player
/// reported (so the panel knows how many marches and how much load the account
/// has) and the five slots.
///
/// The plan lives with the session of the account, so reopening the form shows
/// exactly what was saved; the game tables behind it come from
/// <see cref="Services.FarmCatalog"/>.
/// </summary>
public sealed class AutoFarmSettings
{
    /// <summary>The game gives five march slots at most; the panel shows five.</summary>
    public const int MaxSlots = 5;

    public bool Enabled { get; set; }

    /// <summary>
    /// The human simulator: after every march returns, the next dispatch waits
    /// a random 5–30 s, so the account's rhythm looks like a person playing.
    /// </summary>
    public bool HumanSimulate { get; set; }

    /// <summary>
    /// Developer Mode: the panel shows every march event in detail (dispatch,
    /// arrival, return, rejections). Off, the slots just show "Gathering" and
    /// never churn, so a player never sees the machinery work.
    /// </summary>
    public bool DeveloperMode { get; set; }

    /// <summary>
    /// Auto Disconnect For Next Farm: when every enabled slot's march is
    /// gathering, disconnect the account and reconnect shortly before the
    /// earliest march is due back, instead of staying online idle between
    /// farm cycles.
    /// </summary>
    public bool AutoDisconnectNextFarm { get; set; }

    /// <summary>The castle level to plan with; 0 means "use what the server reports".</summary>
    public uint CastleLevel { get; set; }

    /// <summary>Whether the account has the extra march slot of VIP 6.</summary>
    public bool VipBonus { get; set; }

    public List<AutoFarmSlotPlan> Slots { get; } = CreateSlots();

    public void ConfigureAutomaticSlots(uint slotLimit)
    {
        var enabledSlots = Math.Min(slotLimit, (uint)Slots.Count);
        for (var index = 0; index < Slots.Count; index++)
        {
            var slot = Slots[index];
            slot.Enabled = index < enabledSlots;
            if (slot.Resource is < 1 or > 4)
                slot.Resource = 1;
            slot.VehicleId = 0;
            slot.TroopId = 0;
            slot.TroopCount = 0;
            slot.TargetPercent = 100;
        }
    }

    /// <summary>
    /// Assigns farm resources from the group picker. A fixed mode ("food",
    /// "wood", "steel", "oil") sets every slot and clears the random flag. "random"
    /// sets the flag so the backend picks a resource for each march; the
    /// initial values spread the four resources across slots, shifted by
    /// <paramref name="accountIndex"/>, as a visible starting point.
    /// </summary>
    /// <returns>False when the mode is not recognised; nothing is changed.</returns>
    public bool ApplyFarmResourceMode(string mode, int accountIndex)
    {
        var fixedResource = mode switch
        {
            "food" => 1u,
            "wood" => 2u,
            "steel" => 3u,
            "oil" => 4u,
            "random" => 0u,
            _ => uint.MaxValue
        };
        if (fixedResource == uint.MaxValue)
            return false;

        for (var index = 0; index < Slots.Count; index++)
        {
            Slots[index].RandomResource = fixedResource == 0;
            if (fixedResource != 0)
                Slots[index].Resource = fixedResource;
            else if (index < 4)
                Slots[index].Resource = (uint)((index + accountIndex) % 4 + 1);
            else
                Slots[index].Resource = (uint)Random.Shared.Next(1, 5);
        }
        return true;
    }

    private static List<AutoFarmSlotPlan> CreateSlots()
    {
        var slots = new List<AutoFarmSlotPlan>(MaxSlots);
        for (var i = 0; i < MaxSlots; i++)
            slots.Add(new AutoFarmSlotPlan());
        return slots;
    }
}
