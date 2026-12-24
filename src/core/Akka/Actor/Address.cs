//-----------------------------------------------------------------------
// <copyright file="Address.cs" company="Akka.NET Project">
//     Copyright (C) 2009-2022 Lightbend Inc. <http://www.lightbend.com>
//     Copyright (C) 2013-2025 .NET Foundation <https://github.com/akkadotnet/akka.net>
// </copyright>
//-----------------------------------------------------------------------

using System;
using System.Collections.Generic;
using System.Diagnostics.CodeAnalysis;
using System.Linq;
using Akka.Util;

#nullable enable
namespace Akka.Actor;

/// <summary>
/// The address specifies the physical location under which an Actor can be
/// reached. Examples are local addresses, identified by the <see cref="ActorSystem"/>'s
/// name, and remote addresses, identified by protocol, host and port.
///  
/// This class is sealed to allow use as a case class (copy method etc.); if
/// for example a remote transport would want to associate additional
/// information with an address, then this must be done externally.
/// </summary>
public sealed class Address : IEquatable<Address>, IComparable<Address>, IComparable, ISurrogated, ICloneable
{
    #region comparer

    private sealed class AddressComparer : IComparer<Address?>
    {
        public int Compare(Address? x, Address? y)
        {
            if (x is null) throw new ArgumentNullException(nameof(x));
            if (y is null) throw new ArgumentNullException(nameof(y));

            if (ReferenceEquals(x, y)) return 0;

            var result = string.CompareOrdinal(x.Protocol, y.Protocol);
            if (result != 0) return result;
            result = string.CompareOrdinal(x.System, y.System);
            if (result != 0) return result;
            result = string.CompareOrdinal(x.Host ?? string.Empty, y.Host ?? string.Empty);
            if (result != 0) return result;
            result = (x.Port ?? 0).CompareTo(y.Port ?? 0);
            return result;
        }
    }

    #endregion

    /// <summary>
    /// An <see cref="Address"/> comparer. Compares two addresses by their protocol, name, host and port.
    /// </summary>
    public static readonly IComparer<Address?> Comparer = new AddressComparer();

    /// <summary>
    /// Pseudo address for all systems
    /// </summary>
    public static readonly Address AllSystems = new("akka", "all-systems");

    private string? _toString;

    // UTF-8 byte count of ToString(), computed on first use. Zero means not computed yet; a computed value is never zero.
    private int _toStringUtf8Length;

    /// <summary>
    /// Creates an address from its protocol, actor system name, and optional host and port.
    /// </summary>
    /// <param name="protocol">The transport or address protocol, such as <c>akka</c>.</param>
    /// <param name="system">The actor system name.</param>
    /// <param name="host">The host name or IP address, or <c>null</c> for a local address.</param>
    /// <param name="port">The port number, or <c>null</c> when the address has no port.</param>
    public Address(string protocol, string system, string? host = null, int? port = null)
    {
        Protocol = protocol;
        System = system;
        Host = host?.ToLowerInvariant();
        Port = port;
        _toString = null;
    }

    /// <summary>
    /// The lower-cased host name or IP address, or <c>null</c> for a local address.
    /// </summary>
    public string? Host { get; }

    /// <summary>
    /// The transport port, or <c>null</c> when no port is specified.
    /// </summary>
    public int? Port { get; }

    /// <summary>
    /// The actor system name associated with this address.
    /// </summary>
    public string System { get; }

    /// <summary>
    /// The protocol used to identify the address.
    /// </summary>
    public string Protocol { get; }

    /// <summary>
    /// Returns true if this Address is only defined locally. It is not safe to send locally scoped addresses to remote
    ///  hosts. See also <see cref="HasGlobalScope"/>
    /// </summary>
    public bool HasLocalScope => string.IsNullOrEmpty(Host);

    /// <summary>
    /// Returns true if this Address is usable globally. Unlike locally defined addresses <see cref="HasLocalScope"/>
    /// addresses of global scope are safe to sent to other hosts, as they globally and uniquely identify an addressable
    /// entity.
    /// </summary>
    public bool HasGlobalScope => !string.IsNullOrEmpty(Host);

    private static string CreateLazyToString(Address addr)
    {
        if (!string.IsNullOrWhiteSpace(addr.Host) && addr.Port.HasValue)
            return $"{addr.Protocol}://{addr.System}@{addr.Host}:{addr.Port}";
        if (!string.IsNullOrWhiteSpace(addr.Host)) // host, but no port - rare case
            return $"{addr.Protocol}://{addr.System}@{addr.Host}";

        return $"{addr.Protocol}://{addr.System}";
    }

    /// <summary>
    /// Compares current address with provided one by their protocol, name, host and port.
    /// </summary>
    /// <param name="other">Other address to compare with.</param>
    /// <returns></returns>
    public int CompareTo(Address? other)
    {
        return Comparer.Compare(this, other);
    }

    public override string ToString()
    {
        _toString ??= CreateLazyToString(this);

        return _toString;
    }


    /// <summary>
    /// INTERNAL API. The number of UTF-8 bytes in <see cref="ToString"/>, cached because an address is immutable.
    /// </summary>
    internal int ToStringUtf8Length
    {
        get
        {
            var length = _toStringUtf8Length;
            if (length == 0)
                _toStringUtf8Length = length = global::System.Text.Encoding.UTF8.GetByteCount(ToString());
            return length;
        }
    }

    public bool Equals(Address? other)
    {
        if (other is null) return false;
        if (ReferenceEquals(this, other)) return true;
        return Port == other.Port && string.Equals(Host, other.Host) && string.Equals(System, other.System) && string.Equals(Protocol, other.Protocol);
    }


    public override bool Equals(object? obj) => obj is Address address && Equals(address);

    public override int GetHashCode()
    {
        unchecked
        {
            var hashCode = (Host != null ? Host.GetHashCode() : 0);
            hashCode = (hashCode * 397) ^ Port.GetHashCode();
            hashCode = (hashCode * 397) ^ System.GetHashCode();
            hashCode = (hashCode * 397) ^ Protocol.GetHashCode();
            return hashCode;
        }
    }

    int IComparable.CompareTo(object? obj)
    {
        if (obj is Address address) return CompareTo(address);

        throw new ArgumentException($"Cannot compare {nameof(Address)} with instance of type '{obj?.GetType().FullName ?? "null"}'.");
    }

    /// <summary>
    /// Creates a new copy with the same properties as the current address.
    /// </summary>
    /// <returns>A new copy of the current address</returns>
    public object Clone()
    {
        return new Address(Protocol, System, Host, Port);
    }

    /// <summary>
    /// Creates a new <see cref="Address"/> with a given <paramref name="protocol"/>.
    /// </summary>
    /// <note>
    /// This method is immutable and returns a new instance of the address.
    /// </note>
    /// <param name="protocol">The protocol used to configure the new address.</param>
    /// <returns>A new address with the provided <paramref name="protocol" />.</returns>
    public Address WithProtocol(string protocol)
    {
        return new Address(protocol, System, Host, Port);
    }

    /// <summary>
    /// Creates a new <see cref="Address"/> with a given <paramref name="system"/>.
    /// </summary>
    /// <note>
    /// This method is immutable and returns a new instance of the address.
    /// </note>
    /// <param name="system">The system used to configure the new address.</param>
    /// <returns>A new address with the provided <paramref name="system" />.</returns>
    public Address WithSystem(string system)
    {
        return new Address(Protocol, system, Host, Port);
    }

    /// <summary>
    /// Creates a new <see cref="Address"/> with a given <paramref name="host"/>.
    /// </summary>
    /// <note>
    /// This method is immutable and returns a new instance of the address.
    /// </note>
    /// <param name="host">The host used to configure the new address.</param>
    /// <returns>A new address with the provided <paramref name="host" />.</returns>
    public Address WithHost(string? host = null)
    {
        return new Address(Protocol, System, host, Port);
    }

    /// <summary>
    /// Creates a new <see cref="Address"/> with a given <paramref name="port"/>.
    /// </summary>
    /// <note>
    /// This method is immutable and returns a new instance of the address.
    /// </note>
    /// <param name="port">The port used to configure the new address.</param>
    /// <returns>A new address with the provided <paramref name="port" />.</returns>
    public Address WithPort(int? port = null)
    {
        return new Address(Protocol, System, Host, port);
    }

    /// <summary>
    /// Compares two specified addresses for equality.
    /// </summary>
    /// <param name="left">The first address used for comparison</param>
    /// <param name="right">The second address used for comparison</param>
    /// <returns><c>true</c> if both addresses are equal; otherwise <c>false</c></returns>
    public static bool operator ==(Address? left, Address? right)
    {
        return left?.Equals(right) ?? right is null;
    }

    /// <summary>
    /// Compares two specified addresses for inequality.
    /// </summary>
    /// <param name="left">The first address used for comparison</param>
    /// <param name="right">The second address used for comparison</param>
    /// <returns><c>true</c> if both addresses are not equal; otherwise <c>false</c></returns>
    public static bool operator !=(Address? left, Address? right)
    {
        return !(left == right);
    }

    /// <summary>
    /// Returns this address without its protocol prefix.
    /// </summary>
    /// <returns>The address suffix beginning with the actor system name.</returns>
    public string HostPort()
    {
        return ToString().Substring(Protocol.Length + 3);
    }

    /// <summary>
    /// Parses a new <see cref="Address"/> from a given string
    /// </summary>
    /// <param name="address">The address to parse</param>
    /// <returns>A populated <see cref="Address"/> object with host and port included, if available</returns>
    /// <exception cref="UriFormatException">Thrown if the address is not able to be parsed</exception>
    public static Address Parse(string address)
    {
        var uri = new Uri(address);
        var protocol = uri.Scheme;

        if (string.IsNullOrEmpty(uri.UserInfo))
        {
            var systemName = uri.Host;

            return new Address(protocol, systemName);
        }
        else
        {
            var systemName = uri.UserInfo;
            var host = uri.Host;
            /*
             * Aaronontheweb: in the event that an Address is passed in with port 0, the Uri converts it to -1 (which is invalid.)
             */
            var port = uri.Port;

            return new Address(protocol, systemName, host, port);
        }
    }

    /// <summary>
    /// Parses a new <see cref="Address"/> from a given path
    /// </summary>
    /// <param name="path">The span of address to parse</param>
    /// <param name="address">If <c>true</c>, the parsed <see cref="Address"/>. Otherwise <c>null</c>.</param>
    /// <returns><c>true</c> if the <see cref="Address"/> could be parsed, <c>false</c> otherwise.</returns>
    public static bool TryParse(string path, [NotNullWhen(true)] out Address? address)
    {
        return TryParse(path.AsSpan(), out address);
    }

    /// <summary>
    /// Parses a new <see cref="Address"/> from a given path
    /// </summary>
    /// <param name="path">The span of address to parse</param>
    /// <param name="address">If <c>true</c>, the parsed <see cref="Address"/>. Otherwise <c>null</c>.</param>
    /// <param name="absolutUri">If <c>true</c>, the absolut uri of the path. Otherwise <c>null</c>.</param>
    /// <returns><c>true</c> if the <see cref="Address"/> could be parsed, <c>false</c> otherwise.</returns>
    public static bool TryParse(string path, [NotNullWhen(true)] out Address? address, [NotNullWhen(true)] out string? absolutUri)
    {
        if (TryParse(path.AsSpan(), out address, out var uri))
        {
            absolutUri = uri.ToString();
            return true;
        }

        absolutUri = null;
        return false;
    }

    /// <summary>
    /// Parses a new <see cref="Address"/> from a given path
    /// </summary>
    /// <param name="span">The span of address to parse</param>
    /// <param name="address">If <c>true</c>, the parsed <see cref="Address"/>. Otherwise <c>null</c>.</param>
    /// <returns><c>true</c> if the <see cref="Address"/> could be parsed, <c>false</c> otherwise.</returns>
    public static bool TryParse(ReadOnlySpan<char> span, [NotNullWhen(true)] out Address? address)
    {
        return TryParse(span, out address, out _);
    }

    /// <summary>
    /// Parses a new <see cref="Address"/> from a given path
    /// </summary>
    /// <param name="span">The span of address to parse</param>
    /// <param name="address">If <c>true</c>, the parsed <see cref="Address"/>. Otherwise <c>null</c>.</param>
    /// <param name="absolutUri">If <c>true</c>, the absolut uri of the path. Otherwise default.</param>
    /// <returns><c>true</c> if the <see cref="Address"/> could be parsed, <c>false</c> otherwise.</returns>
    public static bool TryParse(ReadOnlySpan<char> span, [NotNullWhen(true)] out Address? address, out ReadOnlySpan<char> absolutUri)
    {
        address = null;
        absolutUri = default;

        var firstColonPos = span.IndexOf(':');

        if (firstColonPos == -1) // not an absolute Uri
            return false;

        if (firstColonPos is < 4 or > 255)
        {
            //invalid scheme length
            return false;
        }

        Span<char> fullScheme = stackalloc char[firstColonPos];
        span.Slice(0, firstColonPos).ToLowerInvariant(fullScheme);
        if (!fullScheme.StartsWith("akka".AsSpan()))
        {
            //invalid scheme
            return false;
        }

        span = span.Slice(firstColonPos + 1);
        if (span.Length < 2 || !(span[0] == '/' && span[1] == '/'))
            return false;

        span = span.Slice(2); // move past the double //

        // cut the absolute Uri off
        var uriStart = span.IndexOf('/');
        if (uriStart > -1)
        {
            absolutUri = span.Slice(uriStart);
            span = span.Slice(0, uriStart);
        } 
        else
        {
            absolutUri = "/".AsSpan();
        }               

        var firstAtPos = span.IndexOf('@');
        string sysName;

        if (firstAtPos == -1)
        {
            // dealing with an absolute local Uri
            sysName = span.ToString();
            address = new Address(fullScheme.ToString(), sysName);
            return true;
        }

        // dealing with a remote Uri
        sysName = span.Slice(0, firstAtPos).ToString();
        span = span.Slice(firstAtPos + 1);

        /*
         * Need to check for:
         * - IPV4 / hostnames
         * - IPV6 (must be surrounded by '[]') according to spec.
         */
        string host;

        // check for IPV6 first
        var openBracket = span.IndexOf('[');
        var closeBracket = span.IndexOf(']');
        if (openBracket > -1 && closeBracket > openBracket)
        {
            // found an IPV6 address
            host = span.Slice(openBracket, closeBracket - openBracket + 1).ToString();
            span = span.Slice(closeBracket + 1); // advance past the address

            // need to check for trailing colon
            var secondColonPos = span.IndexOf(':');
            if (secondColonPos == -1)
                return false;

            span = span.Slice(secondColonPos + 1);
        }
        else
        {
            var secondColonPos = span.IndexOf(':');
            if (secondColonPos == -1)
                return false;

            host = span.Slice(0, secondColonPos).ToString();

            // move past the host
            span = span.Slice(secondColonPos + 1);
        }

            

        if (SpanHacks.TryParse(span, out var port) && port >= 0)
        {
            address = new Address(fullScheme.ToString(), sysName, host, port);
            return true;
        }

        return false;
    }

    /// <summary>
    /// This class represents a surrogate of an <see cref="Address"/>.
    /// Its main use is to help during the serialization process.
    /// </summary>
    public sealed class AddressSurrogate : ISurrogate
    {
        /// <summary>
        /// The protocol used to identify the serialized address.
        /// </summary>
        public string Protocol { get; set; } = string.Empty;
        /// <summary>
        /// The actor system name associated with the serialized address.
        /// </summary>
        public string System { get; set; } = string.Empty;
        /// <summary>
        /// The host name or IP address, or <c>null</c> for a local address.
        /// </summary>
        public string? Host { get; set; }
        /// <summary>
        /// The port number, or <c>null</c> when the serialized address has no port.
        /// </summary>
        public int? Port { get; set; }
        /// <summary>
        /// Creates a <see cref="Address"/> encapsulated by this surrogate.
        /// </summary>
        /// <param name="system">The actor system that owns this router.</param>
        /// <returns>The <see cref="Address"/> encapsulated by this surrogate.</returns>
        public ISurrogated FromSurrogate(ActorSystem system)
        {
            return new Address(Protocol, System, Host, Port);
        }
    }

    /// <summary>
    /// Creates a surrogate representation of the current <see cref="Address"/>.
    /// </summary>
    /// <param name="system">The actor system that owns this router.</param>
    /// <returns>The surrogate representation of the current <see cref="Address"/>.</returns>
    public ISurrogate ToSurrogate(ActorSystem system)
    {
        return new AddressSurrogate
        {
            Host = Host,
            Port = Port,
            System = System,
            Protocol = Protocol
        };
    }
}

/// <summary>
/// Extractor class for so-called "relative actor paths" - as in "relative URI", not
/// "relative to some other actors."
/// 
/// Examples:
/// 
///  * "grand/child"
///  * "/user/hello/world"
/// </summary>
public static class RelativeActorPath
{

    /// <summary>
    /// Extracts path elements from a relative or absolute actor path string.
    /// </summary>
    /// <param name="addr">A URI-relative actor path, such as <c>child</c> or <c>/user/child</c>.</param>
    /// <returns>The non-empty path elements when the string is a relative URI; otherwise, <c>null</c>.</returns>
    public static IEnumerable<string>? Unapply(string addr)
    {
        try
        {
            var isRelative = Uri.TryCreate(addr, UriKind.Relative, out _);
            if (!isRelative) return null;

            var finalAddr = addr;
            if (!addr.StartsWith('/'))
            {
                //hack to cause the URI not to explode when we're only given an actor name
                finalAddr = "/" + addr;
            }

            return finalAddr.Split('/').SkipWhile(string.IsNullOrEmpty);
        }
        catch (UriFormatException)
        {
            return null;
        }
    }
}
