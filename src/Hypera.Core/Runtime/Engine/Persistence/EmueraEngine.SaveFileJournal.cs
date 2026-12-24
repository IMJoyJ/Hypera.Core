namespace Hypera.Runtime;

public sealed partial class EmueraEngine
{
    /// <summary>
    /// Receives, before a save file is written or deleted, an action that exchanges the file with what it
    /// held before: run once it takes the write back, run again it redoes it. A replay sets it to move the
    /// files along when it seeks.
    /// </summary>
    internal Action<Action>? SaveFileJournal { get; set; }

    private static Action Exchange<T>(Func<T> read, Action<T> write)
    {
        T other = read();
        return () =>
        {
            T current = read();
            write(other);
            other = current;
        };
    }

    private void KeepSaveFile(string path)
    {
        if (SaveFileJournal is not { } journal || _writableStorage is not { } storage)
        {
            return;
        }

        journal(Exchange(
            () => storage.FileExists(path) ? storage.ReadAllBytes(path) : null,
            content =>
            {
                if (content is not null)
                {
                    storage.WriteAllBytes(path, content);
                }
                else if (storage.FileExists(path))
                {
                    storage.DeleteFile(path);
                }
            }));
    }

    private void KeepMemoryFile<TValue>(Dictionary<string, TValue> files, string name) =>
        SaveFileJournal?.Invoke(Exchange(
            () => (Exists: files.TryGetValue(name, out TValue? value), Value: value),
            file =>
            {
                if (file.Exists)
                {
                    files[name] = file.Value!;
                }
                else
                {
                    files.Remove(name);
                }
            }));

    private void KeepMemorySlot(VariableStore vars, int slotNo) =>
        SaveFileJournal?.Invoke(Exchange(() => vars.MemorySaveSlot(slotNo), slot => vars.SetMemorySaveSlot(slotNo, slot)));

    private void KeepMemoryGlobal() =>
        SaveFileJournal?.Invoke(Exchange(() => _memoryGlobalSnapshot, snapshot => _memoryGlobalSnapshot = snapshot));
}
