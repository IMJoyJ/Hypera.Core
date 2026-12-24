using Hypera.Localization;
using System.Xml;
using Hypera.VirtualFs;

namespace Hypera.Runtime.Database;

/// <summary>
/// Anti-XXE streaming reader for EE <c>SQL_IMPORT_MAP_XML</c> files
/// (<c>&lt;map&gt;&lt;p&gt;&lt;k&gt;...&lt;/k&gt;&lt;v&gt;...&lt;/v&gt;&lt;/p&gt;&lt;/map&gt;</c>)
/// loaded strictly from sandboxed <see cref="IVirtualFileSystem"/> or <see cref="IWritableUserStorage"/>.
/// </summary>
public static class DatabaseXmlMapHelper
{
    /// <summary>
    /// Opens an XML map stream strictly from <paramref name="fileSystem"/> or <paramref name="writableStorage"/>
    /// after validating <paramref name="rawXmlPath"/> as a confined relative path.
    /// </summary>
    public static Stream OpenXmlStream(
        IVirtualFileSystem fileSystem,
        IWritableUserStorage? writableStorage,
        string rawXmlPath)
    {
        ArgumentNullException.ThrowIfNull(fileSystem);
        string normalizedPath = DatabasePathValidator.ValidateConfinedRelativePath(rawXmlPath);

        if (fileSystem.FileExists(normalizedPath))
        {
            return fileSystem.OpenRead(normalizedPath);
        }

        if (writableStorage is not null && writableStorage.FileExists(normalizedPath))
        {
            return new MemoryStream(writableStorage.ReadAllBytes(normalizedPath), writable: false);
        }

        throw new FileNotFoundException(EngineText.Of("diag.runtime.xml_map_missing", rawXmlPath), rawXmlPath);
    }

    /// <summary>
    /// Lazily streams <c>(k, v)</c> entries from <paramref name="xmlStream"/> with DTD/XXE processing strictly prohibited
    /// and exact element whitespace preserved.
    /// </summary>
    public static IEnumerable<KeyValuePair<string, string>> ReadKeyValuePairs(Stream xmlStream)
    {
        ArgumentNullException.ThrowIfNull(xmlStream);

        var xmlSettings = new XmlReaderSettings
        {
            DtdProcessing = DtdProcessing.Prohibit,
            XmlResolver = null,
            MaxCharactersFromEntities = 1024,
            IgnoreComments = true,
            IgnoreProcessingInstructions = true,
            IgnoreWhitespace = false,
            CloseInput = false,
        };

        using var xmlReader = XmlReader.Create(xmlStream, xmlSettings);
        while (xmlReader.Read())
        {
            if (xmlReader.NodeType != XmlNodeType.Element ||
                xmlReader.IsEmptyElement ||
                !xmlReader.Name.Equals("p", StringComparison.OrdinalIgnoreCase))
            {
                continue;
            }

            int pairDepth = xmlReader.Depth;
            string key = string.Empty;
            string val = string.Empty;
            bool hasKey = false;

            bool hasMore = xmlReader.Read();
            while (hasMore && !(xmlReader.NodeType == XmlNodeType.EndElement && xmlReader.Depth == pairDepth))
            {
                if (xmlReader.NodeType == XmlNodeType.Element && xmlReader.Depth == pairDepth + 1)
                {
                    if (xmlReader.Name.Equals("k", StringComparison.OrdinalIgnoreCase))
                    {
                        key = xmlReader.ReadElementContentAsString();
                        hasKey = true;
                        continue;
                    }

                    if (xmlReader.Name.Equals("v", StringComparison.OrdinalIgnoreCase))
                    {
                        val = xmlReader.ReadElementContentAsString();
                        continue;
                    }
                }

                hasMore = xmlReader.Read();
            }

            if (hasKey)
            {
                yield return new KeyValuePair<string, string>(key, val);
            }
        }
    }
}
