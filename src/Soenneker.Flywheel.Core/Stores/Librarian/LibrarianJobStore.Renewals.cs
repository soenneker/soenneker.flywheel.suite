namespace Soenneker.Flywheel.Core.Stores.Librarian;

public abstract partial class LibrarianJobStore
{
    // Reserve a session only for the lifetime of an admitted renewal. Duplicates
    // share the reservation through retries, including while waiting for the gate.
    private Dictionary<string, (StoreLane Lane, int Users)>? _activeRenewals;

    private StoreLane ReserveRenewal(string id)
    {
        lock (_renewalLanes)
        {
            _activeRenewals ??= new(StringComparer.Ordinal);
            if (_activeRenewals.TryGetValue(id, out var active))
            {
                _activeRenewals[id] = (active.Lane, active.Users + 1);
                active.Lane.Pending++;
                return active.Lane;
            }

            StoreLane? selected = null;
            for (int i = 0; i < _renewalLanes.Length; i++)
            {
                StoreLane? candidate = _renewalLanes[i];
                if (candidate is null)
                {
                    selected = new StoreLane(renewalOnly: true);
                    Volatile.Write(ref _renewalLanes[i], selected);
                    break;
                }
                if (selected is null || candidate.Pending < selected.Pending) selected = candidate;
                if (selected.Pending == 0) break;
            }
            selected!.Pending++;
            _activeRenewals.Add(id, (selected, 1));
            return selected;
        }
    }

    private void ReleaseRenewal(string id, StoreLane lane)
    {
        lock (_renewalLanes)
        {
            lane.Pending--;
            int users = _activeRenewals![id].Users;
            if (users == 1) _activeRenewals.Remove(id);
            else _activeRenewals[id] = (lane, users - 1);
        }
    }
}
