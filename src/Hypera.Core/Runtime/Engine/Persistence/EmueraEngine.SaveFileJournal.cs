namespace Hypera.Runtime;

public sealed partial class EmueraEngine
{
    /// <summary>
    /// Receives, before a save file is written or deleted, a key that names it and a way to copy what it holds now,
    /// which gives back an action that puts that back. A replay sets it to move the files along when it seeks.
    /// </summary>
    internal Action<object, Func<Action>>? SaveFileJournal { get; set; }

    private static Func<Action> Copy<T>(Func<T> read, Action<T> write) =>
        () =>
        {
            T held = read();
            return () => write(held);
        };

    private void KeepSaveFile(string path)
    {
        if (SaveFileJournal is not { } journal || _writableStorage is not { } storage)
        {
            return;
        }

        journal((storage, path), Copy(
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
        SaveFileJournal?.Invoke((files, name), Copy(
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
        SaveFileJournal?.Invoke((vars, slotNo), Copy(() => vars.MemorySaveSlot(slotNo), slot => vars.SetMemorySaveSlot(slotNo, slot)));

    private void KeepMemoryGlobal() =>
        SaveFileJournal?.Invoke((this, nameof(_memoryGlobalSnapshot)), Copy(() => _memoryGlobalSnapshot, snapshot => _memoryGlobalSnapshot = snapshot));
}
