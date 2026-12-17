#nullable enable
using System;
using System.Collections;
using System.Collections.Concurrent;
using System.Collections.Generic;
using System.Reflection;

namespace NetSync
{
    /// <summary>需要完全自定义线格式的类型可实现此接口（优先于反射序列化）。</summary>
    public interface INetSerializable
    {
        void Serialize(NetWriter writer);

        void Deserialize(NetReader reader);
    }

    /// <summary>
    /// 轻量值序列化器：基元 / string / enum / 数组 / List&lt;T&gt; / NetList&lt;T&gt; /
    /// [Serializable] 类型（字段按名称排序，保证 Unity 与 .NET 两端顺序一致）。
    /// 不依赖 UnityEngine，服务端复算可在纯 .NET 复用。
    /// </summary>
    public static class NetSerializer
    {
        private const int MaxDepth = 16;

        private sealed class TypeShape
        {
            public bool IsSupported;
            public bool IsNetList;
            public bool IsList;
            public bool IsArray;
            public Type? ElementType;
            public FieldInfo[]? Fields;
            public bool IsValueType;
        }

        private static readonly ConcurrentDictionary<Type, TypeShape> Shapes = new ConcurrentDictionary<Type, TypeShape>();

        public static bool IsSupported(Type type)
        {
            return GetShape(type).IsSupported;
        }

        private static TypeShape GetShape(Type type)
        {
            return Shapes.GetOrAdd(type, BuildShape);
        }

        private static TypeShape BuildShape(Type type)
        {
            var shape = new TypeShape { IsValueType = type.IsValueType };

            if (type == typeof(bool) || type == typeof(byte) || type == typeof(sbyte)
                || type == typeof(short) || type == typeof(ushort) || type == typeof(char)
                || type == typeof(int) || type == typeof(uint) || type == typeof(long)
                || type == typeof(ulong) || type == typeof(float) || type == typeof(double)
                || type == typeof(string))
            {
                shape.IsSupported = true;
                return shape;
            }

            if (type.IsEnum)
            {
                shape.IsSupported = true;
                return shape;
            }

            if (typeof(INetSerializable).IsAssignableFrom(type))
            {
                shape.IsSupported = true;
                return shape;
            }

            if (type.IsArray)
            {
                if (type.GetArrayRank() != 1) return shape;
                shape.IsArray = true;
                shape.ElementType = type.GetElementType();
                shape.IsSupported = shape.ElementType != null && IsSupported(shape.ElementType);
                return shape;
            }

            if (type.IsGenericType)
            {
                var def = type.GetGenericTypeDefinition();
                if (def == typeof(List<>) || def == typeof(NetList<>))
                {
                    shape.IsList = true;
                    shape.IsNetList = def == typeof(NetList<>);
                    shape.ElementType = type.GetGenericArguments()[0];
                    shape.IsSupported = IsSupported(shape.ElementType);
                    return shape;
                }

                return shape;
            }

            if (type == typeof(object))
            {
                // 不支持无类型 object 字段
                return shape;
            }

            // [Serializable] 或普通 class/struct：按字段序列化，必须有可用字段
            if (type.IsClass && type.GetConstructor(Type.EmptyTypes) == null)
            {
                return shape;
            }

            var fields = CollectSerializableFields(type);
            shape.Fields = fields;
            for (var i = 0; i < fields.Length; i++)
            {
                if (!IsSupported(fields[i].FieldType))
                {
                    shape.IsSupported = false;
                    return shape;
                }
            }

            shape.IsSupported = fields.Length > 0;
            return shape;
        }

        private static FieldInfo[] CollectSerializableFields(Type type)
        {
            var list = new List<FieldInfo>();
            var current = type;
            while (current != null && current != typeof(object) && current != typeof(ValueType))
            {
                var fields = current.GetFields(BindingFlags.Instance | BindingFlags.Public | BindingFlags.NonPublic | BindingFlags.DeclaredOnly);
                for (var i = 0; i < fields.Length; i++)
                {
                    var f = fields[i];
                    if (f.IsStatic || f.IsInitOnly || f.IsLiteral) continue;
                    if (f.Name.IndexOf('<') >= 0) continue; // backing fields
                    list.Add(f);
                }

                current = current.BaseType;
            }

            // 名称排序保证不同运行时反射顺序一致
            list.Sort((a, b) =>
            {
                var c = string.CompareOrdinal(a.Name, b.Name);
                return c != 0 ? c : string.CompareOrdinal(a.DeclaringType?.FullName, b.DeclaringType?.FullName);
            });
            return list.ToArray();
        }

        public static void Write(NetWriter writer, object? value, Type declaredType)
        {
            WriteInternal(writer, value, declaredType, 0);
        }

        private static void WriteInternal(NetWriter writer, object? value, Type type, int depth)
        {
            if (depth > MaxDepth) throw new InvalidOperationException("NetSerializer depth exceeded: " + type.FullName);

            if (type == typeof(bool))
            {
                writer.WriteBool((bool)(value ?? false));
                return;
            }

            if (type == typeof(byte))
            {
                writer.WriteByte((byte)(value ?? (byte)0));
                return;
            }

            if (type == typeof(sbyte))
            {
                writer.WriteSByte((sbyte)(value ?? (sbyte)0));
                return;
            }

            if (type == typeof(short))
            {
                writer.WriteShort((short)(value ?? (short)0));
                return;
            }

            if (type == typeof(ushort))
            {
                writer.WriteUShort((ushort)(value ?? (ushort)0));
                return;
            }

            if (type == typeof(char))
            {
                writer.WriteUShort((ushort)(char)(value ?? '\0'));
                return;
            }

            if (type == typeof(int))
            {
                writer.WriteInt((int)(value ?? 0));
                return;
            }

            if (type == typeof(uint))
            {
                writer.WriteUInt((uint)(value ?? 0u));
                return;
            }

            if (type == typeof(long))
            {
                writer.WriteLong((long)(value ?? 0L));
                return;
            }

            if (type == typeof(ulong))
            {
                writer.WriteULong((ulong)(value ?? 0UL));
                return;
            }

            if (type == typeof(float))
            {
                writer.WriteFloat((float)(value ?? 0f));
                return;
            }

            if (type == typeof(double))
            {
                writer.WriteDouble((double)(value ?? 0d));
                return;
            }

            if (type == typeof(string))
            {
                writer.WriteString((string?)value);
                return;
            }

            if (type.IsEnum)
            {
                var underlying = Enum.GetUnderlyingType(type);
                WriteInternal(writer, Convert.ChangeType(value ?? Activator.CreateInstance(type), underlying), underlying, depth + 1);
                return;
            }

            if (value is INetSerializable serializable)
            {
                serializable.Serialize(writer);
                return;
            }

            var shape = GetShape(type);
            if (!shape.IsSupported)
            {
                throw new NotSupportedException("NetSerializer unsupported type: " + type.FullName);
            }

            // 数组 / 列表：null 用长度 -1 表示，不写额外的 bool 前缀（与源生成代码线格式一致）
            if (shape.IsArray)
            {
                var array = (Array?)value;
                if (array == null)
                {
                    writer.WriteInt(-1);
                    return;
                }

                writer.WriteInt(array.Length);
                for (var i = 0; i < array.Length; i++)
                {
                    WriteInternal(writer, array.GetValue(i), shape.ElementType!, depth + 1);
                }

                return;
            }

            if (shape.IsList)
            {
                var list = (IList?)value;
                if (list == null)
                {
                    writer.WriteInt(-1);
                    return;
                }

                writer.WriteInt(list.Count);
                for (var i = 0; i < list.Count; i++)
                {
                    WriteInternal(writer, list[i], shape.ElementType!, depth + 1);
                }

                return;
            }

            if (value == null && !type.IsValueType)
            {
                writer.WriteBool(false);
                return;
            }

            if (type.IsValueType == false)
            {
                writer.WriteBool(true);
            }

            if (shape.Fields != null)
            {
                for (var i = 0; i < shape.Fields.Length; i++)
                {
                    var field = shape.Fields[i];
                    WriteInternal(writer, field.GetValue(value), field.FieldType, depth + 1);
                }

                return;
            }

            writer.WriteBool(false);
        }

        public static object? Read(NetReader reader, Type type)
        {
            return ReadInternal(reader, type, 0);
        }

        private static object? ReadInternal(NetReader reader, Type type, int depth)
        {
            if (depth > MaxDepth) throw new InvalidOperationException("NetSerializer depth exceeded: " + type.FullName);

            if (type == typeof(bool)) return reader.ReadBool();
            if (type == typeof(byte)) return reader.ReadByte();
            if (type == typeof(sbyte)) return reader.ReadSByte();
            if (type == typeof(short)) return reader.ReadShort();
            if (type == typeof(ushort)) return reader.ReadUShort();
            if (type == typeof(char)) return (char)reader.ReadUShort();
            if (type == typeof(int)) return reader.ReadInt();
            if (type == typeof(uint)) return reader.ReadUInt();
            if (type == typeof(long)) return reader.ReadLong();
            if (type == typeof(ulong)) return reader.ReadULong();
            if (type == typeof(float)) return reader.ReadFloat();
            if (type == typeof(double)) return reader.ReadDouble();
            if (type == typeof(string)) return reader.ReadString();

            if (type.IsEnum)
            {
                var underlying = Enum.GetUnderlyingType(type);
                var raw = ReadInternal(reader, underlying, depth + 1);
                return Enum.ToObject(type, raw!);
            }

            if (typeof(INetSerializable).IsAssignableFrom(type))
            {
                var serializableInstance = Activator.CreateInstance(type)!;
                ((INetSerializable)serializableInstance).Deserialize(reader);
                return serializableInstance;
            }

            var shape = GetShape(type);
            if (!shape.IsSupported)
            {
                throw new NotSupportedException("NetSerializer unsupported type: " + type.FullName);
            }

            if (shape.IsArray)
            {
                var count = reader.ReadInt();
                if (count < 0) return null;
                var array = Array.CreateInstance(shape.ElementType!, count);
                for (var i = 0; i < count; i++)
                {
                    array.SetValue(ReadInternal(reader, shape.ElementType!, depth + 1), i);
                }

                return array;
            }

            if (shape.IsList)
            {
                var count = reader.ReadInt();
                if (count < 0) return null;
                var list = (IList)Activator.CreateInstance(type)!;
                for (var i = 0; i < count; i++)
                {
                    list.Add(ReadInternal(reader, shape.ElementType!, depth + 1));
                }

                return list;
            }

            if (!type.IsValueType)
            {
                if (!reader.ReadBool()) return null;
            }

            var instance = Activator.CreateInstance(type)!;
            if (shape.Fields != null)
            {
                for (var i = 0; i < shape.Fields.Length; i++)
                {
                    var field = shape.Fields[i];
                    field.SetValue(instance, ReadInternal(reader, field.FieldType, depth + 1));
                }
            }

            return instance;
        }

        /// <summary>按字节比较两个值在同一声明类型下的序列化结果；值相等返回 true。</summary>
        public static bool BytesEqual(object? a, object? b, Type declaredType)
        {
            if (ReferenceEquals(a, b)) return true;
            if (a == null || b == null) return false;
            var wa = new NetWriter(64);
            Write(wa, a, declaredType);
            var wb = new NetWriter(wa.Length);
            Write(wb, b, declaredType);
            var ba = wa.ToArray();
            var bb = wb.ToArray();
            if (ba.Length != bb.Length) return false;
            for (var i = 0; i < ba.Length; i++)
            {
                if (ba[i] != bb[i]) return false;
            }

            return true;
        }
    }
}
