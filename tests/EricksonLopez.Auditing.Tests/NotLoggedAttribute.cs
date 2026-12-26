// Copyright © Erickson Lopez. MIT License.
using System;

namespace EricksonLopez.Auditing.Tests;

/// <summary>
/// Custom marker attribute verifying name-based <c>[NotLogged]</c> recognition by <see cref="EricksonLopez.Auditing.Serilog.SensitiveDataDestructuringPolicy"/>.
/// </summary>
[AttributeUsage(AttributeTargets.Property)]
public sealed class NotLoggedAttribute : Attribute;
