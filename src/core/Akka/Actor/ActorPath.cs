//-----------------------------------------------------------------------
// <copyright file="ActorPath.cs" company="Akka.NET Project">
//     Copyright (C) 2009-2022 Lightbend Inc. <http://www.lightbend.com>
//     Copyright (C) 2013-2025 .NET Foundation <https://github.com/akkadotnet/akka.net>
// </copyright>
//-----------------------------------------------------------------------

using System;
using System.Collections.Generic;
using System.Collections.Immutable;
using System.Diagnostics.CodeAnalysis;
using System.Linq;
using System.Runtime.Serialization;
using Akka.Util;
using Newtonsoft.Json;

#nullable enable
namespace Akka.Actor;

/// <summary>
/// Actor path is a unique path to an actor that shows the creation path
/// up through the actor tree to the root actor.
/// ActorPath defines a natural ordering (so that ActorRefs can be put into
/// collections with this requirement); this ordering is intended to be as fast
/// as possible, which owing to the bottom-up recursive nature of ActorPath
/// is sorted by path elements FROM RIGHT TO LEFT, where RootActorPath >
/// ChildActorPath in case the number of elements is different.
/// Two actor paths are compared equal when they have the same name and parent
/// elements, including the root address information. That does not necessarily
/// mean that they point to the same incarnation of the actor if the actor is
/// re-created with the same path. In other words, in contrast to how actor
/// references are compared the unique id of the actor is not taken into account
/// when comparing actor paths.
/// </summary>
public abstract class ActorPath : IEquatable<ActorPath>, IComparable<ActorPath>, ISurrogated
{
    /// <summary>
    /// This class represents a surrogate of an <see cref="ActorPath"/>.
    /// Its main use is to help during the serialization process.
    /// </summary>
    public sealed class Surrogate : ISurrogate, IEquatable<Surrogate>, IEquatable<ActorPath>
    {
        /// <summary>
        /// Initializes a new instance of the <see cref="Surrogate"/> class.
        /// </summary>
        /// <param name="path">The string representation of the actor path.</param>
        public Surrogate(string path)
        {
            Path = path;
        }

        /// <summary>
        /// The string representation of the actor path
        /// </summary>
        public string Path { get; }

        /// <summary>
        /// Creates an <see cref="ActorPath"/> encapsulated by this surrogate.
        /// </summary>
        /// <param name="system">The actor system that contains this actor path.</param>
        /// <returns>The <see cref="ActorPath"/> encapsulated by this surrogate.</returns>
        /// <exception cref="SerializationException">Thrown when surrogate <see cref="Path"/> could not be parsed into a valid <see cref="ActorPath"/></exception>
        public ISurrogated FromSurrogate(ActorSystem system)
        {
            if (!TryParse(Path, out var path))
                throw new SerializationException("Failed to parse actor path surrogate");
            return path;
        }

        #region Equality

        public bool Equals(Surrogate? other)
        {
            if (other is null) return false;
            return ReferenceEquals(this, other) || StringComparer.Ordinal.Equals(Path, other.Path);
        }

        public bool Equals(ActorPath? other)
        {
            if (other is null) return false;
            return StringComparer.Ordinal.Equals(Path, other.ToSerializationFormat());
        }

        public override bool Equals(object? obj)
        {
            if (obj is null) return false;
            if (ReferenceEquals(this, obj)) return true;
            if (obj is ActorPath actorPath) return Equals(actorPath);
            return Equals(obj as Surrogate);
        }

        public override int GetHashCode()
        {
            return Path.GetHashCode();
        }

        #endregion
    }

    public const string ValidSymbols = "\"-_.*$+:@&=,!~';()";

    /// <summary>
    /// A small bool array, indexed by the ASCII code (0..127), containing <c>true</c> for valid chars
    /// and <c>false</c> for invalid characters.
    /// </summary>
    private static readonly bool[] ValidAscii = Enumerable.Range(0, 128).Select(c => (c >= 'a' && c <= 'z')
            || (c >= 'A' && c <= 'Z') || (c >= '0' && c <= '9') || ValidSymbols.Contains((char)c))
        .ToArray();

    /// <summary>
    /// A human-readable description of a valid actor name. This is used in several places to throw
    /// exceptions when the caller supplies invalid actor names.
    /// </summary>
    internal const string ValidActorNameDescription=
        $"Actor paths MUST: not start with `$`, not be empty, and only contain ASCII letters, digits and these special characters: `{ValidSymbols}`";

    /// <summary>
    /// Method that checks if actor name conforms to RFC 2396, http://www.ietf.org/rfc/rfc2396.txt
    /// Note that AKKA JVM does not allow parenthesis ( ) but, according to RFC 2396 those are allowed, and
    /// since we use URL Encode to create valid actor names, we must allow them.
    /// </summary>
    /// <param name="s">The string to verify for conformity</param>
    /// <returns>True if the path element is valid</returns>
    public static bool IsValidPathElement(string s)
    {
        return !string.IsNullOrEmpty(s) && !s.StartsWith('$') && Validate(s);
    }

    private static bool IsValidChar(char c) => c < 128 && ValidAscii[c];

    private static bool IsHexChar(char c) => (c >= 'a' && c <= 'f') || (c >= 'A' && c <= 'F') ||
                                             (c >= '0' && c <= '9');

    private static bool Validate(string chars)
    {
        var len = chars.Length;
        var pos = 0;
        while (pos < len)
        {
            if (IsValidChar(chars[pos]))
            {
                pos += 1;
            }
            else if (chars[pos] == '%' && pos + 2 < len && IsHexChar(chars[pos + 1]) && IsHexChar(chars[pos + 2]))
            {
                pos += 3;
            }
            else
            {
                return false;
            }
        }
        return true;
    }

    private readonly int _depth;

    // UTF-8 byte count of the path elements plus the '#uid' fragment, computed on first use. Zero means not computed
    // yet; a computed value is never zero. A racing recompute stores the same value, so no synchronization is needed.
    private int _elementsWithUidUtf8Length;

    /// <summary>
    /// Initializes a new instance of the <see cref="ActorPath" /> class as root.
    /// </summary>
    /// <param name="address"> The address. </param>
    /// <param name="name"> The name. </param>
    protected ActorPath(Address address, string name)
    {
        Address = address;
        Parent = null;
        _depth = 0;
        Name = name;
        Uid = ActorCell.UndefinedUid;
    }

    /// <summary>
    /// Initializes a new instance of the <see cref="ActorPath" /> class as child.
    /// </summary>
    /// <param name="parentPath"> The parentPath. </param>
    /// <param name="name"> The name. </param>
    /// <param name="uid"> The uid. </param>
    /// <exception cref="ArgumentOutOfRangeException">Thrown when <paramref name="uid"/> is negative.</exception>
    protected ActorPath(ActorPath parentPath, string name, long uid)
    {
        // guard for possible null parentPath
        Parent = parentPath ?? throw new ArgumentNullException(nameof(parentPath));
        Address = parentPath.Address;
        _depth = parentPath._depth + 1;
        Name = name;
        Uid = RequireNonNegativeUid(uid);
    }

    private static long RequireNonNegativeUid(long uid)
    {
        if (uid < 0)
            throw new ArgumentOutOfRangeException(nameof(uid), uid, "An actor uid must be non-negative.");
        return uid;
    }

    /// <summary>
    /// Gets the name.
    /// </summary>
    /// <value> The name. </value>
    public string Name { get; }

    /// <summary>
    /// The Address under which this path can be reached; walks up the tree to
    /// the RootActorPath.
    /// </summary>
    /// <value> The address. </value>
    public Address Address { get; }

    /// <summary>
    /// Gets the uid.
    /// </summary>
    /// <value> The uid. </value>
    public long Uid { get; }

    /// <summary>
    /// The path of the parent to this actor.
    /// </summary>
    public ActorPath? Parent { get; }

    /// <summary>
    /// The depth of the actor.
    /// </summary>
    public int Depth => _depth;

    /// <summary>
    /// Gets the elements.
    /// </summary>
    /// <value> The elements. </value>
    public IReadOnlyList<string> Elements
    {
        get
        {
            if (_depth == 0)
                return ImmutableArray<string>.Empty;

            var b = ImmutableArray.CreateBuilder<string>(_depth);
            b.Count = _depth;
            var p = this;
            for (var i = 0; i < _depth; i++)
            {
                b[_depth - i - 1] = p!.Name;
                p = p.Parent;
            }
            return b.MoveToImmutable();
        }
    }

    /// <summary>
    /// INTERNAL API.
    ///
    /// Used in Akka.Remote - when resolving deserialized local actor references
    /// we need to be able to include the UID at the tail end of the elements.
    ///
    /// It's implemented in this class because we don't have an ActorPathExtractor equivalent.
    /// </summary>
    internal IReadOnlyList<string> ElementsWithUid
    {
        get
        {
            if (_depth == 0)
                return ImmutableArray<string>.Empty;

            var b = ImmutableArray.CreateBuilder<string>(_depth);
            b.Count = _depth;
            var p = this;
            for (var i = 0; i < _depth; i++)
            {
                b[_depth - i - 1] = i > 0 ? p!.Name : AppendUidFragment(p!.Name);
                p = p.Parent;
            }
            return b.MoveToImmutable();
        }
    }

    /// <summary>
    /// The root actor path.
    /// </summary>
    [JsonIgnore]
    public ActorPath Root => ParentOf(0);

    public bool Equals(ActorPath? other)
    {
        if (other is null || _depth != other._depth)
            return false;

        if (ReferenceEquals(this, other))
            return true;

        if (!Address.Equals(other.Address))
            return false;

        var a = this;
        var b = other;
        while (true)
        {
            if (ReferenceEquals(a, b))
                return true;
            if (a is null || b is null)
                return false;
            if (a.Name != b.Name)
                return false;

            a = a.Parent;
            b = b.Parent;
        }
    }

    public int CompareTo(ActorPath? other)
    {
        if (_depth == 0)
        {
            if (other is null || other._depth > 0) return 1;
            return StringComparer.Ordinal.Compare(ToString(), other.ToString());
        }
        return InternalCompareTo(this, other);
    }

    private static int InternalCompareTo(ActorPath? left, ActorPath? right)
    {
        while (true)
        {
            if (ReferenceEquals(left, right)) return 0;
            if (right is null) return 1;
            if (left is null) return -1;

            if (left._depth == 0) return left.CompareTo(right);

            if (right._depth == 0) return -right.CompareTo(left);

            var nameCompareResult = StringComparer.Ordinal.Compare(left.Name, right.Name);
            if (nameCompareResult != 0) return nameCompareResult;

            left = left.Parent;
            right = right.Parent;
        }
    }

    /// <summary>
    /// Creates a copy of the given ActorPath and applies a new Uid
    /// </summary>
    /// <param name="uid"> The uid. </param>
    /// <returns> ActorPath. </returns>
    /// <exception cref="ArgumentOutOfRangeException">Thrown when <paramref name="uid"/> is negative.</exception>
    public ActorPath WithUid(long uid)
    {
        RequireNonNegativeUid(uid);
        if (_depth == 0)
        {
            if (uid != 0) throw new NotSupportedException("RootActorPath must have undefined Uid");
            return this;
        }

        // Parent should never be null here, unless we have a malformed/corrupted ActorPath
        if (Parent is null)
            throw new InvalidOperationException("ActorPath.Parent should never be null when Depth is greater than 0");
        
        return uid != Uid ? new ChildActorPath(Parent, Name, uid) : this;
    }

    /// <summary>
    /// Creates a new <see cref="ChildActorPath"/> with the specified parent <paramref name="path"/>
    /// and the specified <paramref name="name"/>.
    /// </summary>
    /// <param name="path">The parent path of the newly created actor path</param>
    /// <param name="name">The name of child actor path</param>
    /// <returns>A newly created <see cref="ChildActorPath"/></returns>
    public static ActorPath operator /(ActorPath path, string name)
    {
        var (s, uid) = ActorCell.GetNameAndUid(name);
        return new ChildActorPath(path, s, uid);
    }

    /// <summary>
    /// Creates a new <see cref="ActorPath"/> by appending all the names in <paramref name="name"/>
    /// to the specified <paramref name="path"/>.
    /// </summary>
    /// <param name="path">The base path of the newly created actor path.</param>
    /// <param name="name">The names being appended to the specified <paramref name="path"/>.</param>
    /// <returns>A newly created <see cref="ActorPath"/></returns>
    public static ActorPath operator /(ActorPath path, IEnumerable<string> name)
    {
        var a = path;
        foreach (var element in name)
        {
            if (!string.IsNullOrEmpty(element))
                a /= element;
        }
        return a;
    }

    /// <summary>
    /// Returns a parent of depth
    /// 0: Root, 1: Guardian, ..., -1: Parent, -2: GrandParent
    /// </summary>
    /// <param name="depth">The parent depth, negative depth for reverse lookup</param>
    public ActorPath ParentOf(int depth)
    {
        var current = this;
        if (depth >= 0)
        {
            while (current!._depth > depth)
            {
                current = current.Parent;
            }
        }
        else
        {
            for (var i = depth; i < 0 && current!._depth > 0; i++)
            {
                current = current.Parent;
            }
        }
        return current!;
    }

    /// <summary>
    /// Creates an <see cref="ActorPath"/> from the specified <paramref name="path"/>.
    /// </summary>
    /// <param name="path">The string representing a possible <see cref="ActorPath"/></param>
    /// <exception cref="UriFormatException">
    /// This exception is thrown if the given <paramref name="path"/> cannot be parsed into an <see cref="ActorPath"/>.
    /// </exception>
    /// <returns>A newly created <see cref="ActorPath"/></returns>
    public static ActorPath Parse(string path)
    {
        return TryParse(path, out var actorPath)
            ? actorPath
            : throw new UriFormatException($"Can not parse an ActorPath: {path}");
    }

    private const string UserElementName = "user";
    private const string SystemElementName = "system";
    private const string TempElementName = "temp";

    /// <summary>
    /// Returns a shared constant for the well-known root element names, and allocates a new string otherwise.
    /// </summary>
    private static string ToPathElementName(ReadOnlySpan<char> element)
    {
        if (element.SequenceEqual(UserElementName.AsSpan())) return UserElementName;
        if (element.SequenceEqual(SystemElementName.AsSpan())) return SystemElementName;
        if (element.SequenceEqual(TempElementName.AsSpan())) return TempElementName;
        return element.ToString();
    }

    /// <summary>
    /// Tries to parse the uri, which should be a full uri, i.e containing protocol.
    /// For example "akka://System/user/my-actor"
    /// </summary>
    /// <param name="path">The string actor path to be parsed</param>
    /// <param name="actorPath">When this method returns, contains the parsed <see cref="ActorPath"/> value is the operation succeeded, <c>null</c> if it failed</param>
    /// <returns><c>true</c> if <paramref name="path"/> can be parsed into a valid actor path</returns>
    public static bool TryParse(string path, [NotNullWhen(true)] out ActorPath? actorPath)
    {
        if (!TryParseAddress(path, out var address, out var absoluteUri))
        {
            actorPath = null;
            return false;
        }

        return TryParse(new RootActorPath(address), absoluteUri, out actorPath);
    }

    /// <summary>
    /// Tries to parse the uri, which should be a uri not containing protocol.
    /// For example "/user/my-actor"
    /// </summary>
    /// <param name="basePath">The base path, normally a root path</param>
    /// <param name="absoluteUri">The path components to be appended to the <paramref name="basePath"/></param>
    /// <param name="actorPath">When this method returns, contains the concatenated <see cref="ActorPath"/> value of <paramref name="basePath"/> and <paramref name="absoluteUri"/></param>
    /// <returns>Always returns <c>true</c></returns>
    public static bool TryParse(ActorPath basePath, string absoluteUri, out ActorPath actorPath)
    {
        return TryParse(basePath, absoluteUri.AsSpan(), out actorPath);
    }

    /// <summary>
    /// Tries to parse the uri, which should be a uri not containing protocol.
    /// For example "/user/my-actor"
    /// </summary>
    /// <param name="basePath">The base path, normally a root path</param>
    /// <param name="absoluteUri">The path components to be appended to the <paramref name="basePath"/></param>
    /// <param name="actorPath">When this method returns, contains the concatenated <see cref="ActorPath"/> value of <paramref name="basePath"/> and <paramref name="absoluteUri"/></param>
    /// <returns>Always returns <c>true</c></returns>
    public static bool TryParse(ActorPath basePath, ReadOnlySpan<char> absoluteUri, out ActorPath actorPath)
    {
        actorPath = basePath;

        // check for Uri fragment here
        int nextSlash;

        do
        {
            nextSlash = absoluteUri.IndexOf('/');
            if (nextSlash > 0)
            {
                var name = ToPathElementName(absoluteUri.Slice(0, nextSlash));
                actorPath = new ChildActorPath(actorPath, name, ActorCell.UndefinedUid);
            }
            else if (nextSlash < 0 && absoluteUri.Length > 0) // final segment
            {
                var fragLoc = absoluteUri.IndexOf('#');
                if (fragLoc > -1)
                {
                    var fragment = absoluteUri.Slice(fragLoc + 1);
                    var fragValue = ActorCell.ParseUidFragment(fragment);
                    absoluteUri = absoluteUri.Slice(0, fragLoc);
                    actorPath = new ChildActorPath(actorPath, ToPathElementName(absoluteUri), fragValue);
                }
                else
                {
                    actorPath = new ChildActorPath(actorPath, ToPathElementName(absoluteUri), ActorCell.UndefinedUid);
                }

            }

            absoluteUri = absoluteUri.Slice(nextSlash + 1);
        }
        while (nextSlash >= 0);

        return true;
    }

    /// <summary>
    /// Attempts to parse an <see cref="Address"/> from a stringified <see cref="ActorPath"/>.
    /// </summary>
    /// <param name="path">The string representation of the <see cref="ActorPath"/>.</param>
    /// <param name="address">If <c>true</c>, the parsed <see cref="Address"/>. Otherwise <c>null</c>.</param>
    /// <returns><c>true</c> if the <see cref="Address"/> could be parsed, <c>false</c> otherwise.</returns>
    public static bool TryParseAddress(string path, out Address? address)
    {
        return TryParseAddress(path, out address, out var _);
    }

    /// <summary>
    /// Attempts to parse an <see cref="Address"/> from a stringified <see cref="ActorPath"/>.
    /// </summary>
    /// <param name="path">The string representation of the <see cref="ActorPath"/>.</param>
    /// <param name="address">If <c>true</c>, the parsed <see cref="Address"/>. Otherwise <c>null</c>.</param>
    /// <param name="absoluteUri">A <see cref="ReadOnlySpan{T}"/> containing the path following the address.</param>
    /// <returns><c>true</c> if the <see cref="Address"/> could be parsed, <c>false</c> otherwise.</returns>
    public static bool TryParseAddress(string path, [NotNullWhen(true)] out Address? address, out ReadOnlySpan<char> absoluteUri)
    {
        address = null;

        if (!TryParseParts(path.AsSpan(), out var addressSpan, out absoluteUri))
            return false;

        if (!Address.TryParse(addressSpan, out address))
            return false;

        return true;
    }

    /// <summary>
    /// Attempts to parse an <see cref="Address"/> from a stringified <see cref="ActorPath"/>.
    /// </summary>
    /// <param name="path">The string representation of the <see cref="ActorPath"/>.</param>
    /// <param name="address">A <see cref="ReadOnlySpan{T}"/> containing the address part.</param>
    /// <param name="absoluteUri">A <see cref="ReadOnlySpan{T}"/> containing the path following the address.</param>
    /// <returns><c>true</c> if the path parts could be parsed, <c>false</c> otherwise.</returns>
    public static bool TryParseParts(ReadOnlySpan<char> path, out ReadOnlySpan<char> address, out ReadOnlySpan<char> absoluteUri)
    {
        var firstAtPos = path.IndexOf(':');
        if (firstAtPos is < 4 or > 255)
        {
            //missing or invalid scheme
            address = default;
            absoluteUri = path;
            return false;
        }

        var doubleSlash = path.Slice(firstAtPos + 1);
        if (doubleSlash.Length < 2 || !(doubleSlash[0] == '/' && doubleSlash[1] == '/'))
        {
            //missing double slash
            address = default;
            absoluteUri = path;
            return false;
        }

        var nextSlash = path.Slice(firstAtPos + 3).IndexOf('/');
        if (nextSlash == -1)
        {
            address = path;
            absoluteUri = "/".AsSpan(); // RELY ON THE JIT
        }
        else
        {
            address = path.Slice(0, firstAtPos + 3 + nextSlash);
            absoluteUri = path.Slice(address.Length);
        }

        return true;
    }


    /// <summary>
    /// Joins this instance.
    /// </summary>
    /// <param name="prefix">the address or empty</param>
    /// <param name="uid">Optional - the UID for this path.</param>
    /// <returns> System.String. </returns>
    private string Join(ReadOnlySpan<char> prefix, long? uid = null)
    {
        var totalLength = JoinedLength(prefix.Length, uid);
        var buffer = totalLength < 1024 ? stackalloc char[totalLength] : new char[totalLength];
        JoinInto(prefix, uid, buffer);
        return buffer.ToString(); //todo use string.Create() when available
    }

    /// <summary>
    /// The number of characters <see cref="Join"/> produces for a prefix of <paramref name="prefixLength"/> characters.
    /// </summary>
    private int JoinedLength(int prefixLength, long? uid)
    {
        if (_depth == 0)
            return prefixLength + 1;

        var totalLength = prefixLength;
        var p = this;
        while (p!._depth > 0)
        {
            totalLength += p.Name.Length + 1;
            p = p.Parent;
        }

        // 1 extra character for the '#'
        if (uid != null)
            totalLength += SpanHacks.Int64SizeInCharacters(uid.Value) + 1;

        return totalLength;
    }

    /// <summary>
    /// Writes the characters of <see cref="Join"/> into <paramref name="buffer"/>, which must be exactly
    /// <see cref="JoinedLength"/> characters long.
    /// </summary>
    private void JoinInto(ReadOnlySpan<char> prefix, long? uid, Span<char> buffer)
    {
        prefix.CopyTo(buffer);
        if (_depth == 0)
        {
            buffer[buffer.Length - 1] = '/';
            return;
        }

        var uidSizeHint = uid != null ? SpanHacks.Int64SizeInCharacters(uid.Value) + 1 : 0;
        var offset = buffer.Length - uidSizeHint;

        // append UID span first
        if (uid != null)
        {
            buffer[offset] = '#';
            SpanHacks.TryFormat(uid.Value, offset + 1, ref buffer, uidSizeHint - 1); // -1 for the '#'
        }

        // Concatenate segments (in reverse order) into buffer with '/' prefixes
        var p = this;
        while (p!._depth > 0)
        {
            var name = p.Name.AsSpan();
            offset -= name.Length + 1;
            buffer[offset] = '/';
            name.CopyTo(buffer.Slice(offset + 1, name.Length));
            p = p.Parent;
        }
    }

    /// <summary>
    /// INTERNAL API. The number of UTF-8 bytes in the path elements (<c>/user/a/b</c>, or <c>/</c> for a root),
    /// followed by <c>#uid</c> when the uid is defined. This is the part of the serialized form that follows the
    /// address. The result is cached because paths are immutable.
    /// </summary>
    internal int ElementsWithUidUtf8Length
    {
        get
        {
            var length = _elementsWithUidUtf8Length;
            if (length == 0)
                _elementsWithUidUtf8Length = length = ComputeElementsWithUidUtf8Length();
            return length;
        }
    }

    private int ComputeElementsWithUidUtf8Length()
    {
        if (_depth == 0)
            return 1;

        var total = 0;
        var p = this;
        while (p!._depth > 0)
        {
            // '/' + element name
            total += global::System.Text.Encoding.UTF8.GetByteCount(p.Name) + 1;
            p = p.Parent;
        }

        // '#' + ASCII digits of the uid
        if (Uid != ActorCell.UndefinedUid)
            total += SpanHacks.Int64SizeInCharacters(Uid) + 1;

        return total;
    }

    /// <summary>
    /// String representation of the path elements, excluding the address
    /// information. The elements are separated with "/" and starts with "/",
    /// e.g. "/user/a/b".
    /// </summary>
    /// <returns> System.String. </returns>
    public string ToStringWithoutAddress()
    {
        return Join(ReadOnlySpan<char>.Empty);
    }

    public override string ToString()
    {
        return Join(Address.ToString().AsSpan());
    }

    /// <summary>
    /// Returns a string representation of this instance including uid.
    /// </summary>
    /// <returns>The path string with the address and a nonzero actor UID, when one is defined.</returns>
    public string ToStringWithUid()
    {
        return Uid != ActorCell.UndefinedUid ? $"{ToStringWithAddress()}#{Uid}" : ToStringWithAddress();
    }

    /// <summary>
    /// Creates a child with the specified name
    /// </summary>
    /// <param name="childName"> Name of the child. </param>
    /// <returns> ActorPath. </returns>
    public ActorPath Child(string childName)
    {
        return this / childName;
    }

    public override int GetHashCode()
    {
        unchecked
        {
            var hash = 17;
            hash = (hash * 23) ^ Address.GetHashCode();
            for (var p = this; p is not null; p = p.Parent)
                hash = (hash * 23) ^ p.Name.GetHashCode();
            return hash;
        }
    }

    public override bool Equals(object? obj)
    {
        return obj is ActorPath path && Equals(path);
    }

    /// <summary>
    /// Compares two specified actor paths for equality.
    /// </summary>
    /// <param name="left">The first actor path used for comparison</param>
    /// <param name="right">The second actor path used for comparison</param>
    /// <returns><c>true</c> if both actor paths are equal; otherwise <c>false</c></returns>
    public static bool operator ==(ActorPath? left, ActorPath? right)
    {
        return left?.Equals(right) ?? right is null;
    }

    /// <summary>
    /// Compares two specified actor paths for inequality.
    /// </summary>
    /// <param name="left">The first actor path used for comparison</param>
    /// <param name="right">The second actor path used for comparison</param>
    /// <returns><c>true</c> if both actor paths are not equal; otherwise <c>false</c></returns>
    public static bool operator !=(ActorPath? left, ActorPath? right)
    {
        return !(left == right);
    }

    /// <summary>
    /// Generate String representation, with the address in the RootActorPath.
    /// </summary>
    /// <returns> System.String. </returns>
    public string ToStringWithAddress()
    {
        return ToStringWithAddress(Address, false);
    }

    private string ToStringWithAddress(bool includeUid)
    {
        return ToStringWithAddress(Address, includeUid);
    }

    /// <summary>
    /// Formats this path for serialization, including the actor UID when it is defined.
    /// </summary>
    /// <returns>The serialized actor path string.</returns>
    public string ToSerializationFormat()
    {
        return ToStringWithAddress(true);
    }

    /// <summary>
    /// Formats this path for serialization using the supplied address for local paths.
    /// </summary>
    /// <param name="address">The address to use when this path's address has no host and port.</param>
    /// <returns>The serialized actor path string, including a nonzero actor UID when defined.</returns>
    public string ToSerializationFormatWithAddress(Address address)
    {
        if (IgnoreActorRef.IsIgnoreRefPath(this))
        {
            // we never change address for IgnoreActorRef
            return ToString();
        }
        var result = ToStringWithAddress(address, true);
        return result;
    }

    /// <summary>
    /// INTERNAL API. The number of characters in <see cref="ToSerializationFormatWithAddress(Address)"/>.
    /// </summary>
    internal int SerializationFormatWithAddressLength(Address address)
    {
        var prefix = SerializationFormatPrefix(address, out var uid);
        return JoinedLength(prefix.Length, uid);
    }

    /// <summary>
    /// INTERNAL API. Writes the characters of <see cref="ToSerializationFormatWithAddress(Address)"/> into
    /// <paramref name="destination"/> without creating the string. <paramref name="destination"/> must be exactly
    /// <see cref="SerializationFormatWithAddressLength"/> characters long.
    /// </summary>
    internal void FormatSerializationWithAddress(Address address, Span<char> destination)
    {
        var prefix = SerializationFormatPrefix(address, out var uid);
        JoinInto(prefix.AsSpan(), uid, destination);
    }

    /// <summary>
    /// The address prefix and uid that <see cref="ToSerializationFormatWithAddress(Address)"/> joins with the path elements.
    /// </summary>
    private string SerializationFormatPrefix(Address address, out long? uid)
    {
        uid = null;

        // we never change address for IgnoreActorRef, and its string form has no uid
        if (IgnoreActorRef.IsIgnoreRefPath(this))
            return Address.ToString();

        if (Uid != ActorCell.UndefinedUid)
            uid = Uid;

        return Address is { Host: not null, Port: not null } ? Address.ToString() : address.ToString();
    }

    private string AppendUidFragment(string withAddress)
    {
        return Uid != ActorCell.UndefinedUid ? $"{withAddress}#{Uid}" : withAddress;
    }

    /// <summary>
    /// Generate String representation, replacing the Address in the RootActorPath
    /// with the given one unless this path’s address includes host and port
    /// information.
    /// </summary>
    /// <param name="address"> The address. </param>
    /// <returns> System.String. </returns>
    public string ToStringWithAddress(Address address)
    {
        return ToStringWithAddress(address, false);
    }

    private string ToStringWithAddress(Address address, bool includeUid)
    {
        if (IgnoreActorRef.IsIgnoreRefPath(this))
        {
            // we never change address for IgnoreActorRef
            return ToString();
        }

        long? uid = null;
        if (includeUid && Uid != ActorCell.UndefinedUid)
            uid = Uid;

        if (Address is { Host: not null, Port: not null })
            return Join(Address.ToString().AsSpan(), uid);

        return Join(address.ToString().AsSpan(), uid);
    }

    /// <summary>
    /// Joins actor path elements with slash separators.
    /// </summary>
    /// <param name="pathElements">The path elements to join.</param>
    /// <returns>The elements separated by <c>/</c>, without adding address information.</returns>
    public static string FormatPathElements(IEnumerable<string> pathElements)
    {
        return string.Join("/", pathElements);
    }

    /// <summary>
    /// Creates a surrogate representation of the current <see cref="ActorPath"/>.
    /// </summary>
    /// <param name="system">The actor system that references this actor path.</param>
    /// <returns>The surrogate representation of the current <see cref="ActorPath"/>.</returns>
    public ISurrogate ToSurrogate(ActorSystem system)
    {
        return new Surrogate(ToSerializationFormat());
    }
}

/// <summary>
/// Actor paths for root guardians, such as "/user" and "/system"
/// </summary>
public sealed class RootActorPath : ActorPath
{
    /// <summary>
    /// Initializes a new instance of the <see cref="RootActorPath" /> class.
    /// </summary>
    /// <param name="address"> The address. </param>
    /// <param name="name"> The name. </param>
    public RootActorPath(Address address, string name = "")
        : base(address, name)
    {
    }

}

/// <summary>
/// Actor paths for child actors, which is to say any non-guardian actor.
/// </summary>
public sealed class ChildActorPath : ActorPath
{
    /// <summary>
    /// Initializes a new instance of the <see cref="ChildActorPath" /> class.
    /// </summary>
    /// <param name="parentPath"> The parent path. </param>
    /// <param name="name"> The name. </param>
    /// <param name="uid"> The uid. </param>
    /// <exception cref="ArgumentOutOfRangeException">Thrown when <paramref name="uid"/> is negative.</exception>
    public ChildActorPath(ActorPath parentPath, string name, long uid)
        : base(parentPath, name, uid)
    {
    }
}
