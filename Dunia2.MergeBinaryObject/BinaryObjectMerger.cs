using System.Collections.Concurrent;
using Gibbed.Dunia2.BinaryObjectInfo;
using Gibbed.Dunia2.FileFormats;
using System.Xml;
using System.Xml.Linq;
using System.Xml.XPath;

namespace Dunia2.MergeBinaryObject
{
    public class BinaryObjectMerger
    {

        private readonly HashSet<string> _loadedMods;

        private readonly ConcurrentDictionary<string, Dictionary<ulong, BinaryObject>> _cachedIds = [];

        private readonly Importing _importing = new(InfoManager.Load(Gibbed.ProjectData.Manager.Load().ActiveProject.ListsPath));


        public BinaryObjectMerger(HashSet<string> loadedMods)
        {
            _loadedMods = loadedMods;
        }

        public void InsertAllIds(string fileName, BinaryObject root)
        {
            _cachedIds.TryAdd(fileName, []);

            foreach (BinaryObject obj in root.Children)
            {
                if (TryGetId(obj, out ulong id))
                    _cachedIds[fileName].TryAdd(id, obj);
            }
        }

        public BinaryObject Merge(BinaryObject root, XDocument file, string fileName, int logId)
        {
            PassthroughData passthroughData = new PassthroughData
            {
                CachedFilename = fileName,
                LogId = logId
            };

            //Store variables into data first.
            XElement? variables = file.Root?.Element("variables");
            if (variables != null)
            {
                foreach (XElement variable in variables.Elements())
                {
                    string? fieldVal = variable.Attribute("type")?.Value;
                    passthroughData.Variables.Add(new UserVariable
                    {
                        Name = variable.Name.LocalName.ToLower(),
                        Value = variable.Value,
                        Type = string.IsNullOrWhiteSpace(fieldVal) ? "BinHex" : fieldVal
                    });
                }
            }

            foreach (XElement node in file.Root.Elements())
            {
                BinaryObject? obj = null;
                bool idSystem = false;
                passthroughData.moddedUid = false;

                if (node.NodeType == XmlNodeType.Comment)
                    continue;

                if (node.Name.LocalName.Equals("variables"))
                    continue;

                if (node.Attribute("modded") != null && node.Attribute("modded").Value == "1")
                    passthroughData.moddedUid = true;

                //if someone puts an id, use that as the parent
                if (node.Attribute("id") != null)
                {
                    BinaryObject? specifiedObj = GrabSpecifiedObject(node.Attribute("id").Value, ((IXmlLineInfo)node).LineNumber, passthroughData);
                    if (specifiedObj == null)
                    {
                        Console.WriteLine($"Could not find id {node.Attribute("id").Value}.");
                        continue;
                    }

                    obj = specifiedObj;
                    idSystem = true;

                    if (node.Attribute("depth") == null)
                        node.SetAttributeValue("depth", "root");
                }

                if (node.Attribute("depth") == null)
                {
                    Console.WriteLine($"Depth not found on line {((IXmlLineInfo)node).LineNumber}, skipping command.");
                    continue;
                }

                string fullDepth = node.Attribute("depth").Value;
                List<string> depth = fullDepth.Split(":").ToList();

                if (depth.Count == 0)
                {
                    Console.WriteLine($"Depth is empty on line {((IXmlLineInfo)node).LineNumber}, skipping command.");
                    continue;
                }

                //Modder should not be allowed to delete the root of a file
                if (depth[0].Equals("root") && node.Name.LocalName.Equals("delete") && obj == null)
                {
                    Console.WriteLine("Deleting the entire file is not allowed ;)");
                    continue;
                }

                Console.WriteLine($"[{passthroughData.LogId}]: Modifying depth {fullDepth} {(idSystem ? $"at entity {node.Attribute("id").Value} " : "")}on line {((IXmlLineInfo)node).LineNumber}... ");

                if (!ParseValidMods(node, passthroughData))
                    continue;

                //Find parent BinaryObject (used for deleting objects)
                BinaryObject? parent = Traverse(obj ?? root, depth, passthroughData);
                obj = parent;

                //Remove all but the last one so we have a faster traverse
                depth.RemoveRange(0, depth.Count - 1);

                if (depth.Count > 0 && !depth[0].Equals("root"))
                    obj = Traverse(parent, depth, passthroughData, 1);

                if (depth.Count > 0 && depth[0].Equals("root") && idSystem)
                    parent = root;

                if (obj == null)
                {
                    Console.WriteLine($"[{passthroughData.LogId}]: BinaryObject not found or deleted, skipping command.");
                    continue;
                }

                TryGetId(obj, out ulong id);

                switch (node.Name.LocalName)
                {
                    case "add":
                        AddObject(node.Elements(), obj, passthroughData);
                        Console.WriteLine($"[{passthroughData.LogId}]: Finished");
                        break;
                    case "edit":
                        EditObject(node, obj, passthroughData);
                        Console.WriteLine($"[{passthroughData.LogId}]: Finished");
                        break;
                    case "editall":
                        ScanAllFields(node, obj, passthroughData);
                        Console.WriteLine($"[{passthroughData.LogId}]: Finished");
                        break;
                    case "delete":
                        DeleteObject(node, parent, obj, passthroughData, id);
                        Console.WriteLine($"[{passthroughData.LogId}]: Finished");
                        break;
                }
            }
            return root;
        }

        private void AddObject(IEnumerable<XElement> xmlData, BinaryObject obj, PassthroughData passthroughData)
        {
            foreach (XElement element in xmlData)
            {
                AddObject(element, obj, passthroughData);
            }
        }

        private void AddObject(XElement element, BinaryObject obj, PassthroughData passthroughData)
        {
            //Dump custom variables into element before importing
            var variableFields = element.Descendants("field").Where(field => field.Attribute("type")?.Value == "Variable");
            if (variableFields.Any(field => !ModifyFieldWithVariable(field, passthroughData)))
                return;

            BinaryObject newObject = _importing.Import(null, string.Empty, element.CreateNavigator());
            ulong id = 0;

            //grab id if it exists
            if (newObject.NameHash == 0x0984415E && newObject.Fields.TryGetValue(0x11d3633a, out byte[]? value))
                id = BitConverter.ToUInt64(value);

            //change obj if found in cached
            if (id != 0 && _cachedIds[passthroughData.CachedFilename].TryGetValue(id, out BinaryObject? main))
            {
                Console.WriteLine($"[{passthroughData.LogId}]: Merging with existing id {id}");

                foreach (var field in newObject.Fields)
                {
                    main.Fields[field.Key] = field.Value;
                }

                foreach (var child in newObject.Children)
                {
                    main.Children.Add(child);
                    InsertUids(child);
                }

                return;
            }

            InsertUids(newObject);
            obj.Children.Add(newObject);

            //cache this id if not found
            if (id != 0 && !_cachedIds[passthroughData.CachedFilename].ContainsKey(id))
                _cachedIds[passthroughData.CachedFilename][id] = newObject;
        }

        //New objects should be given null Child Indexes as these are designed to find original depth values.
        private void InsertUids(BinaryObject obj)
        {
            obj.ChildIndex = -1;
            foreach (BinaryObject child in obj.Children)
            {
                InsertUids(child);
            }
        }

        /* Edit commands can have multiple fields edited into its depth. So we read the whole object for every single field to merge into the file. */
        private void EditObject(XElement xmlData, BinaryObject obj, PassthroughData passthroughData, bool editAll = false)
        {
            foreach (XElement node in xmlData.Elements())
            {
                EditField(node, obj, editAll, passthroughData);
            }
        }

        private void EditField(XElement node, BinaryObject obj, bool editAll, PassthroughData passthroughData)
        {
            uint id = GetFieldHash(node);

            if (node.Name.LocalName.Equals("object") && !editAll)
            {
                BinaryObject? child = SearchByNameAndIndex(obj, node, passthroughData, id);

                switch (child)
                {
                    case null when id == 0:
                        Console.WriteLine($"[{passthroughData.LogId}]: Could not find depth or name on line {((IXmlLineInfo)node).LineNumber}.");
                        return;
                    case null:
                        AddObject(node, obj, passthroughData);
                        return;
                    default:
                        EditObject(node, child, passthroughData);
                        return;
                }
            }

            if (!obj.Fields.ContainsKey(id) && editAll)
                return;

            if (node.Attribute("hash") == null && node.Attribute("name") == null)
            {
                Console.WriteLine($"[{passthroughData.LogId}]: Couldn't find a hash or name attribute in {node}.");
                return;
            }

            if (node.Attribute("type") == null)
            {
                Console.WriteLine($"[{passthroughData.LogId}]: Couldn't find a type attribute in {node}.");
                return;
            }

            if (!ModifyFieldWithVariable(node, passthroughData))
                return;

            if (!Enum.TryParse(node.Attribute("type").Value, true, out FieldType type))
            {
                Console.WriteLine($"[{passthroughData.LogId}]: Unknown field type: {node.Attribute("type").Value}");
                return;
            }

            byte[]? bytes = FieldTypeSerializers.Serialize(type, node.Value);
            if (bytes == null)
                return;

            if (obj.Fields.TryAdd(id, bytes))
                return;

            if (string.IsNullOrWhiteSpace(node.Value))
                //Delete field if value is empty
                obj.Fields.Remove(id);
            else
                //Replace value in field
                obj.Fields[id] = bytes;
        }

        //When it comes to editing all fields only fields that exist should work.
        //We do not want a new field for every object if someone sets the depth to root.
        private void ScanAllFields(XElement xmlData, BinaryObject obj, PassthroughData passthroughData)
        {
            foreach (XElement node in xmlData.Elements())
            {
                EditField(node, obj, true, passthroughData);
            }

            foreach (BinaryObject child in obj.Children)
            {
                ScanAllFields(xmlData, child, passthroughData);
            }
        }

        private void DeleteObject(XElement element, BinaryObject parent, BinaryObject obj, PassthroughData passthroughData, ulong parentId)
        {
            var childElements = element.Elements("object");
            if (childElements.Count() == 0)
            {
                parent.Children.Remove(obj);
                _cachedIds[passthroughData.CachedFilename].Remove(parentId);
                return;
            }

            foreach (XElement child in childElements)
            {
                uint id = GetFieldHash(child);

                BinaryObject? childObj = SearchByNameAndIndex(obj, child, passthroughData, id);

                if (childObj == null)
                {
                    Console.WriteLine($"[{passthroughData.LogId}]: Could not find depth or name on line {((IXmlLineInfo)element).LineNumber}.");
                    continue;
                }

                DeleteObject(child, obj, childObj, passthroughData, 0);
            }
        }

        //We look to see if there is a modded object that is being requested through id.
        //This way we can let modders easily specify that they want to edit/delete/etc. a specific object not in the base game.
        private BinaryObject? GrabSpecifiedObject(string idStr, int lineNumber, PassthroughData passthroughData)
        {
            ulong id = 0;

            if (string.IsNullOrWhiteSpace(idStr))
            {
                Console.WriteLine($"id attribute is empty on line {lineNumber}.");
                return null;
            }

            //0xFFFFFFFFFFFFFFFF
            if (idStr.StartsWith("0x") && idStr.Length == 18)
                id = BitConverter.ToUInt64(Convert.FromHexString(idStr.Substring(2)));

            if (id == 0)
                ulong.TryParse(idStr, out id);

            if (id != 0 && _cachedIds[passthroughData.CachedFilename].TryGetValue(id, out var obj))
                return obj;

            Console.WriteLine($"Could not find object {idStr} on line {lineNumber}, skipping command.");
            return null;
        }

        private BinaryObject? SearchByNameAndIndex(BinaryObject obj, XElement element, PassthroughData passthroughData, uint id)
        {
            if (!int.TryParse(element.Attribute("depth")?.Value, out int index) && id == 0)
            {
                Console.WriteLine($"[{passthroughData.LogId}]: Could not find depth or name on line {((IXmlLineInfo)element).LineNumber}.");
                return null;
            }

            BinaryObject? child = id == 0 ? Traverse(obj, [index.ToString()], passthroughData, 1) : obj.Children.Where(child => child.NameHash == id).ElementAtOrDefault(index);
            //We do this to stay strict on modded objects. If a command is looking for the original depth and it got deleted/doesn't exist the mod maker should know.
            if (child != null && !passthroughData.moddedUid && child.ChildIndex == -1)
                child = null;

            return child;
        }

        private BinaryObject? Traverse(BinaryObject? obj, List<string> depth, PassthroughData passthroughData, int depthCountThreshold = 2)
        {
            while (true)
            {
                if (obj == null) return null;

                if (depth.Count < depthCountThreshold) return obj;

                //Rid of child we need at the moment then recursively get through until we have our target
                if (!int.TryParse(depth.First(), out int index))
                {
                    Console.WriteLine($"[{passthroughData.LogId}]: Bad depth value, is it formatted correctly?");
                    return null;
                }

                depth.RemoveAt(0);

                if (passthroughData.moddedUid && index >= obj.Children.Count) return null;

                //If original instead, grab the last child, if it's index is less or no childs were found then it's also a goner.
                if (index >= obj.Children.Count && (obj.Children.Count == 0 || obj.Children.Last().ChildIndex < index)) return null;

                //If the childIndex does not match that means this depth has been modified, find the original childIndex if possible.
                if (!passthroughData.moddedUid && (index >= obj.Children.Count || obj.Children[index].ChildIndex != index))
                {
                    BinaryObject foundChild = obj.Children.FirstOrDefault(child => child.ChildIndex == index);
                    if (foundChild == null) return null;

                    index = obj.Children.IndexOf(foundChild);
                }

                obj = obj.Children[index];
                depthCountThreshold = 2;
            }
        }

        private uint GetFieldHash(XElement element)
        {
            string value;

            if (element.Attribute("hash") != null)
            {
                value = element.Attribute("hash").Value;
                return Convert.ToUInt32(value, 16);
            }

            if (element.Attribute("name") != null)
            {
                value = element.Attribute("name").Value;
                return CRC32.Hash(value);
            }

            return 0;
        }

        private bool TryGetId(BinaryObject obj, out ulong id)
        {
            id = 0;
            if (!obj.Fields.TryGetValue(0x11d3633a, out byte[]? value))
                return false;

            id = BitConverter.ToUInt64(value);
            return true;
        }

        private bool ParseValidMods(XElement element, PassthroughData passthroughData)
        {
            //check for blacklisted mods
            XAttribute attribute = element.Attribute("blacklisted_mods");
            if (attribute != null && !string.IsNullOrWhiteSpace(attribute.Value))
            {
                string[] mods = attribute.Value.Split();
                foreach (string mod in mods)
                {
                    if (_loadedMods.Contains(mod))
                    {
                        Console.WriteLine($"[{passthroughData.LogId}]: Blacklisted mod {mod} found, skipping...");
                        return false;
                    }
                }
            }

            //now required mods
            attribute = element.Attribute("required_mods");
            if (attribute != null && !string.IsNullOrWhiteSpace(attribute.Value))
            {
                string[] mods = attribute.Value.Split();
                foreach (string mod in mods)
                {
                    if (!_loadedMods.Contains(mod))
                    {
                        Console.WriteLine($"[{passthroughData.LogId}]: Required mod {mod} not found, skipping...");
                        return false;
                    }
                }
            }

            return true;
        }

        private bool ModifyFieldWithVariable(XElement field, PassthroughData passthroughData)
        {
            UserVariable? userVar = passthroughData.Variables.FirstOrDefault(customVariable => customVariable.Name.Equals(field.Value.ToLower()));

            if (field.Attribute("type")?.Value != "Variable")
                return true;

            if (userVar == null)
            {
                Console.WriteLine($"[{passthroughData.LogId}]: Could not find variable {field.Value}");
                return false;
            }

            if (field.Attribute("type") == null)
            {
                Console.WriteLine($"[{passthroughData.LogId}]: Could not find type attribute.");
                return false;
            }

            field.Attribute("type").Value = userVar.Type;
            field.Value = userVar.Value;
            return true;
        }
    }

    internal record UserVariable
    {
        public required string Name, Type, Value;
    }

    internal record PassthroughData
    {
        public readonly HashSet<UserVariable> Variables = [];

        public required int LogId;

        public required string CachedFilename;

        public bool moddedUid;
    }
}
