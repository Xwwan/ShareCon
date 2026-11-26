using ShareCon.Platform.Mac;

var cases = new (string Name, int Mac, int Hid)[]
{
    ("A", 0, 0x04),
    ("left Command", 55, 0xE3),
    ("right Command", 54, 0xE7),
    ("F12", 111, 0x45),
    ("ISO section", 10, 0x64),
    ("left arrow", 123, 0x50),
    ("keypad enter", 76, 0x58)
};

foreach (var item in cases)
{
    if (!MacKeyMap.TryGetHid(item.Mac, out int hid) || hid != item.Hid)
        throw new Exception($"{item.Name}: expected HID {item.Hid:X2}, got {hid:X2}");
    if (!MacKeyMap.TryGetMac(item.Hid, out ushort mac) || mac != item.Mac)
        throw new Exception($"{item.Name}: reverse map returned macOS key {mac}");
}
if (MacKeyMap.TryGetHid(63, out _))
    throw new Exception("Fn is not a standard keyboard-page HID key and must remain unsupported.");

Console.WriteLine($"Mac HID mapping: {cases.Length} representative round trips and Fn exclusion passed.");
