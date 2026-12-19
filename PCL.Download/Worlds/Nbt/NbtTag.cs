using System.Collections.Generic;

namespace PCL.Download.Worlds.Nbt;

/// <summary>NBT 标签基类。只覆盖存档里会出现的类型，数值一律按 Java 的有符号语义保存。</summary>
public abstract class NbtTag
{
    public abstract byte TagId { get; }
}

public sealed class NbtByte(sbyte value) : NbtTag
{
    public sbyte Value { get; set; } = value;
    public override byte TagId => 1;
}

public sealed class NbtShort(short value) : NbtTag
{
    public short Value { get; set; } = value;
    public override byte TagId => 2;
}

public sealed class NbtInt(int value) : NbtTag
{
    public int Value { get; set; } = value;
    public override byte TagId => 3;
}

public sealed class NbtLong(long value) : NbtTag
{
    public long Value { get; set; } = value;
    public override byte TagId => 4;
}

public sealed class NbtFloat(float value) : NbtTag
{
    public float Value { get; set; } = value;
    public override byte TagId => 5;
}

public sealed class NbtDouble(double value) : NbtTag
{
    public double Value { get; set; } = value;
    public override byte TagId => 6;
}

public sealed class NbtByteArray(byte[] value) : NbtTag
{
    public byte[] Value { get; set; } = value;
    public override byte TagId => 7;
}

public sealed class NbtString(string value) : NbtTag
{
    public string Value { get; set; } = value;
    public override byte TagId => 8;
}

public sealed class NbtIntArray(int[] value) : NbtTag
{
    public int[] Value { get; set; } = value;
    public override byte TagId => 11;
}

public sealed class NbtLongArray(long[] value) : NbtTag
{
    public long[] Value { get; set; } = value;
    public override byte TagId => 12;
}

public sealed class NbtList(byte elementType) : NbtTag
{
    /// <summary>元素类型；空列表为 0（TAG_End）。</summary>
    public byte ElementType { get; set; } = elementType;
    public List<NbtTag> Items { get; } = [];
    public override byte TagId => 9;

    public IEnumerable<NbtString> Strings()
    {
        foreach (var item in Items)
            if (item is NbtString text) yield return text;
    }
}

public sealed class NbtCompound : NbtTag
{
    private readonly List<KeyValuePair<string, NbtTag>> _children = [];

    public IReadOnlyList<KeyValuePair<string, NbtTag>> Children => _children;
    public int Count => _children.Count;
    public override byte TagId => 10;

    public NbtTag? Get(string name)
    {
        foreach (var child in _children)
            if (string.Equals(child.Key, name, StringComparison.Ordinal)) return child.Value;
        return null;
    }

    public T? Get<T>(string name) where T : NbtTag => Get(name) as T;

    public string? GetString(string name) => (Get(name) as NbtString)?.Value;

    public bool TryGetString(string name, out string value)
    {
        if (Get(name) is NbtString text)
        {
            value = text.Value;
            return true;
        }
        value = "";
        return false;
    }

    public void Set(string name, NbtTag value)
    {
        for (var i = 0; i < _children.Count; i++)
        {
            if (!string.Equals(_children[i].Key, name, StringComparison.Ordinal)) continue;
            _children[i] = new KeyValuePair<string, NbtTag>(name, value);
            return;
        }
        _children.Add(new KeyValuePair<string, NbtTag>(name, value));
    }

    public void SetString(string name, string value) => Set(name, new NbtString(value));

    public bool Remove(string name)
    {
        for (var i = 0; i < _children.Count; i++)
        {
            if (!string.Equals(_children[i].Key, name, StringComparison.Ordinal)) continue;
            _children.RemoveAt(i);
            return true;
        }
        return false;
    }

    /// <summary>深度优先遍历自身与全部子容器（含列表里的 compound）。</summary>
    public IEnumerable<NbtCompound> Descendants()
    {
        yield return this;
        foreach (var child in _children)
        {
            switch (child.Value)
            {
                case NbtCompound compound:
                    foreach (var nested in compound.Descendants()) yield return nested;
                    break;
                case NbtList { Items: var items }:
                    foreach (var item in items)
                        if (item is NbtCompound itemCompound)
                            foreach (var nested in itemCompound.Descendants())
                                yield return nested;
                    break;
            }
        }
    }
}
