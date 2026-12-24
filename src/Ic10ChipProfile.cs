// Copyright (c) 2026 Aelita Styles
// SPDX-License-Identifier: MIT

using System;
using System.Collections.Generic;

namespace Stationeers.Compiler;

/// <summary>
/// Hardware limits for a target Stationeers programmable chip profile.
/// </summary>
public sealed class Ic10ChipProfile {
	public string Name { get; }
	public int MaxLines { get; }
	public int MaxBytes { get; }
	public int OpsPerTick { get; }
	public int StackSize { get; }

	public Ic10ChipProfile(string name, int maxLines, int maxBytes, int opsPerTick, int stackSize) {
		Name = name;
		MaxLines = maxLines;
		MaxBytes = maxBytes;
		OpsPerTick = opsPerTick;
		StackSize = stackSize;
	}

	public static readonly Ic10ChipProfile Vanilla = new("vanilla", 128, 4096, 128, 512);
	public static readonly Ic10ChipProfile Ic08 = new("ic08", 256, 8192, 128, 256);
	public static readonly Ic10ChipProfile Ic10 = new("ic10", 512, 16384, 128, 512);
	public static readonly Ic10ChipProfile Ic8S = new("ic8s", 256, 8192, 256, 512);
	public static readonly Ic10ChipProfile Ic20 = new("ic20", 1024, 32768, 128, 1024);
	public static readonly Ic10ChipProfile Ic1S = new("ic1s", 512, 16384, 256, 1024);
	public static readonly Ic10ChipProfile Ic2S = new("ic2s", 1024, 32768, 256, 2048);
	public static readonly Ic10ChipProfile Ic1X = new("ic1x", 512, 16384, 512, 2048);

	public static readonly IReadOnlyList<Ic10ChipProfile> All = new[] {
		Vanilla, Ic08, Ic10, Ic8S, Ic20, Ic1S, Ic2S, Ic1X
	};

	/// <summary>
	/// Looks up a chip profile by case-insensitive name (for example, <c>vanilla</c>, <c>ic10</c>, or <c>ic2s</c>).
	/// </summary>
	public static bool TryParse(string name, out Ic10ChipProfile profile) {
		profile = Vanilla;
		if (string.IsNullOrWhiteSpace(name)) return false;
		string key = name.Trim();
		for (int i = 0; i < All.Count; i++) {
			if (string.Equals(All[i].Name, key, StringComparison.OrdinalIgnoreCase)) {
				profile = All[i];
				return true;
			}
		}
		return false;
	}
}
