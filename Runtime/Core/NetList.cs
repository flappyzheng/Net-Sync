#nullable enable
using System;
using System.Collections;
using System.Collections.Generic;

namespace NetSync
{
    /// <summary>
    /// Mirror SyncList 的轻量替代。标在 <see cref="SyncVarAttribute"/> 字段上，
    /// 服务器修改后由同步 tick 整体下发（列表规模小时足够，免去增量协议）。
    /// 客户端反序列化时原地清空/回填，保持只读字段引用不变。
    /// </summary>
    public sealed class NetList<T> : IList<T>, IList
    {
        private readonly List<T> _items = new List<T>();

        public int Count => _items.Count;

        public bool IsReadOnly => false;

        public T this[int index]
        {
            get => _items[index];
            set => _items[index] = value;
        }

        object? IList.this[int index]
        {
            get => _items[index];
            set => _items[index] = (T)value!;
        }

        public void Add(T item)
        {
            _items.Add(item);
        }

        int IList.Add(object? value)
        {
            _items.Add((T)value!);
            return _items.Count - 1;
        }

        public void Clear()
        {
            _items.Clear();
        }

        public bool Contains(T item)
        {
            return _items.Contains(item);
        }

        public void CopyTo(T[] array, int arrayIndex)
        {
            _items.CopyTo(array, arrayIndex);
        }

        public int IndexOf(T item)
        {
            return _items.IndexOf(item);
        }

        public void Insert(int index, T item)
        {
            _items.Insert(index, item);
        }

        public bool Remove(T item)
        {
            return _items.Remove(item);
        }

        public void RemoveAt(int index)
        {
            _items.RemoveAt(index);
        }

        public IEnumerator<T> GetEnumerator()
        {
            return _items.GetEnumerator();
        }

        IEnumerator IEnumerable.GetEnumerator()
        {
            return _items.GetEnumerator();
        }

        bool IList.Contains(object? value)
        {
            return value is T item && _items.Contains(item);
        }

        int IList.IndexOf(object? value)
        {
            return value is T item ? _items.IndexOf(item) : -1;
        }

        void IList.Insert(int index, object? value)
        {
            _items.Insert(index, (T)value!);
        }

        void IList.Remove(object? value)
        {
            if (value is T item) _items.Remove(item);
        }

        bool IList.IsFixedSize => false;

        bool IList.IsReadOnly => false;

        object ICollection.SyncRoot => this;

        bool ICollection.IsSynchronized => false;

        void ICollection.CopyTo(Array array, int index)
        {
            ((ICollection)_items).CopyTo(array, index);
        }
    }
}
