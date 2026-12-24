// Copyright (c) 2026 Aelita Styles
// SPDX-License-Identifier: MIT

using System;
using System.Globalization;
using System.IO;
using System.Text;

namespace Stationeers.Compiler.Cli;

/// <summary>
/// Minimal <c>Content-Length</c> framed JSON-RPC transport over raw streams for LSP stdio communication.
/// </summary>
internal static class LspTransport {
	private static readonly Encoding Utf8NoBom = new UTF8Encoding(encoderShouldEmitUTF8Identifier: false);

	/// <summary>Reads the next framed JSON-RPC payload, or returns <c>null</c> on EOF.</summary>
	public static string ReadMessage(Stream input) {
		int contentLength = ReadContentLength(input);
		if (contentLength < 0) return null;
		if (contentLength == 0) return string.Empty;

		byte[] buffer = new byte[contentLength];
		int offset = 0;
		while (offset < contentLength) {
			int read = input.Read(buffer, offset, contentLength - offset);
			if (read <= 0) return null;
			offset += read;
		}
		return Utf8NoBom.GetString(buffer);
	}

	/// <summary>Writes a UTF-8 JSON-RPC payload prefixed with its <c>Content-Length</c> header.</summary>
	public static void WriteMessage(Stream output, string json) {
		byte[] body = Utf8NoBom.GetBytes(json);
		byte[] header = Utf8NoBom.GetBytes($"Content-Length: {body.Length.ToString(CultureInfo.InvariantCulture)}\r\n\r\n");
		output.Write(header, 0, header.Length);
		output.Write(body, 0, body.Length);
		output.Flush();
	}

	private static int ReadContentLength(Stream input) {
		int contentLength = -1;
		while (true) {
			string line = ReadHeaderLine(input);
			if (line == null) return -1;
			if (line.Length == 0) return contentLength;
			if (line.StartsWith("Content-Length:", StringComparison.OrdinalIgnoreCase)) {
				string raw = line.Substring("Content-Length:".Length).Trim();
				int.TryParse(raw, NumberStyles.Integer, CultureInfo.InvariantCulture, out contentLength);
			}
		}
	}

	private static string ReadHeaderLine(Stream input) {
		StringBuilder sb = new();
		while (true) {
			int b = input.ReadByte();
			if (b < 0) return sb.Length == 0 ? null : sb.ToString();
			if (b == '\n') {
				if (sb.Length > 0 && sb[sb.Length - 1] == '\r') {
					sb.Length--;
				}
				return sb.ToString();
			}
			sb.Append((char)b);
		}
	}
}
