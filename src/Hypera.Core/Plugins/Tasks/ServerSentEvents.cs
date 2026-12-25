using System.Text;

namespace Hypera.Plugins;

internal sealed class ServerSentEvents(Action<string, string, string> deliver)
{
    private readonly StringBuilder _line = new();
    private readonly StringBuilder _data = new();
    private string _name = string.Empty;
    private string _id = string.Empty;
    private bool _hasData;
    private bool _afterReturn;

    public int Length => _line.Length + _data.Length;

    public void Push(string text)
    {
        foreach (char c in text)
        {
            if (c == '\n' && _afterReturn)
            {
                _afterReturn = false;
                continue;
            }

            _afterReturn = c == '\r';
            if (c is '\r' or '\n')
            {
                EndLine();
            }
            else
            {
                _line.Append(c);
            }
        }
    }

    private void EndLine()
    {
        string line = _line.ToString();
        _line.Clear();
        if (line.Length == 0)
        {
            Dispatch();
            return;
        }

        int colon = line.IndexOf(':', StringComparison.Ordinal);
        string field = colon < 0 ? line : line[..colon];
        string value = colon < 0 ? string.Empty : line[(colon + 1)..];
        value = value.StartsWith(' ') ? value[1..] : value;
        switch (field)
        {
            case "data":
                if (_hasData)
                {
                    _data.Append('\n');
                }

                _data.Append(value);
                _hasData = true;
                break;

            case "event":
                _name = value;
                break;

            case "id" when !value.Contains('\0', StringComparison.Ordinal):
                _id = value;
                break;
        }
    }

    private void Dispatch()
    {
        if (_hasData)
        {
            deliver(_data.ToString(), _name.Length == 0 ? "message" : _name, _id);
        }

        _data.Clear();
        _hasData = false;
        _name = string.Empty;
    }
}
