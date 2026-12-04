import 'dart:async';
import 'dart:collection';
import 'dart:convert';
import 'dart:io';

import 'package:http/http.dart' as http;
import 'package:shared_preferences/shared_preferences.dart';

import 'api_config.dart';

class ServerTarget {
  final String host;
  final int port;

  const ServerTarget({
    required this.host,
    this.port = 5000,
  });

  String get authority => '$host:$port';
  String get origin => 'http://$authority';
  String get apiBaseUrl => '$origin/api';
  String get healthUrl => '$apiBaseUrl/health';

  static ServerTarget? tryParse(String raw) {
    String value = raw.trim();
    if (value.isEmpty) return null;

    if (!value.contains('://')) {
      value = 'http://$value';
    }

    final Uri? uri = Uri.tryParse(value);
    if (uri == null || uri.host.trim().isEmpty) {
      return null;
    }

    final int port = uri.hasPort ? uri.port : 5000;
    if (port <= 0 || port > 65535) {
      return null;
    }

    return ServerTarget(
      host: uri.host.trim(),
      port: port,
    );
  }

  @override
  bool operator ==(Object other) =>
      other is ServerTarget &&
      other.host == host &&
      other.port == port;

  @override
  int get hashCode => Object.hash(host, port);
}

class ServerConnectionService {
  const ServerConnectionService();

  static const String _hostKey = 'server_host';
  static const String _portKey = 'server_port';
  static const Duration _quickTimeout =
      Duration(milliseconds: 700);
  static const Duration _scanTimeout =
      Duration(milliseconds: 550);
  static const int _scanBatchSize = 32;

  Future<ServerTarget?> loadSavedTarget() async {
    final SharedPreferences preferences =
        await SharedPreferences.getInstance();
    final String host =
        preferences.getString(_hostKey)?.trim() ?? '';
    final int port = preferences.getInt(_portKey) ?? 5000;

    if (host.isEmpty || port <= 0 || port > 65535) {
      return null;
    }

    return ServerTarget(host: host, port: port);
  }

  Future<void> saveTarget(ServerTarget target) async {
    final SharedPreferences preferences =
        await SharedPreferences.getInstance();
    await preferences.setString(_hostKey, target.host);
    await preferences.setInt(_portKey, target.port);
  }

  Future<void> applyTarget(
    ServerTarget target, {
    bool persist = true,
  }) async {
    ApiConfig.configureServer(
      host: target.host,
      port: target.port,
    );

    if (persist) {
      await saveTarget(target);
    }
  }

  Future<bool> isReachable(
    ServerTarget target, {
    Duration timeout = const Duration(seconds: 2),
  }) async {
    final http.Client client = http.Client();
    try {
      return await _probe(
        client,
        target,
        timeout: timeout,
      );
    } finally {
      client.close();
    }
  }

  Future<bool> isOnSameWifiNetwork(ServerTarget target) async {
    // Android Emulator truy cập máy host qua alias đặc biệt 10.0.2.2.
    // Trên thiết bị thật, địa chỉ này sẽ không qua bước probe nếu không có Backend.
    if (target.host == '10.0.2.2') {
      return true;
    }

    final String? targetPrefix =
        _privateIpv4PrefixForHost(target.host);
    if (targetPrefix == null) {
      return false;
    }

    final List<String> wifiPrefixes =
        await _wifiIpv4Prefixes();
    return wifiPrefixes.contains(targetPrefix);
  }

  Future<bool> connectTo(ServerTarget target) async {
    final bool sameWifi = await isOnSameWifiNetwork(target);
    if (!sameWifi) return false;

    final bool reachable = await isReachable(target);
    if (!reachable) return false;

    await applyTarget(target);
    return true;
  }

  Future<ServerTarget?> findAvailableServer({
    void Function(String message)? onProgress,
  }) async {
    final LinkedHashSet<ServerTarget> preferred =
        LinkedHashSet<ServerTarget>();

    final ServerTarget? saved = await loadSavedTarget();
    if (saved != null) {
      preferred.add(saved);
    }

    // Android Emulator truy cập máy Windows qua 10.0.2.2.
    preferred.add(
      const ServerTarget(host: '10.0.2.2', port: 5000),
    );

    final http.Client client = http.Client();
    try {
      for (final ServerTarget target in preferred) {
        onProgress?.call(
          'Đang thử máy chủ ${target.authority}...',
        );

        final bool sameWifi =
            await isOnSameWifiNetwork(target);
        if (!sameWifi) {
          continue;
        }

        final bool ok = await _probe(
          client,
          target,
          timeout: _quickTimeout,
        );
        if (ok) {
          await applyTarget(target);
          return target;
        }
      }

      onProgress?.call(
        'Đang tự tìm máy chủ trong Wi-Fi hiện tại...',
      );

      final List<String> prefixes =
          await _wifiIpv4Prefixes();

      for (final String prefix in prefixes) {
        final ServerTarget? target =
            await _scanPrefix(
          client,
          prefix,
          attempted: preferred,
          onProgress: onProgress,
        );

        if (target != null) {
          await applyTarget(target);
          return target;
        }
      }
    } finally {
      client.close();
    }

    return null;
  }

  Future<ServerTarget?> _scanPrefix(
    http.Client client,
    String prefix, {
    required Set<ServerTarget> attempted,
    void Function(String message)? onProgress,
  }) async {
    for (int start = 1; start <= 254; start += _scanBatchSize) {
      final int end =
          (start + _scanBatchSize - 1).clamp(1, 254).toInt();

      onProgress?.call(
        'Đang dò $prefix.$start - $prefix.$end...',
      );

      final List<ServerTarget> targets = <ServerTarget>[];
      for (int host = start; host <= end; host++) {
        final ServerTarget target = ServerTarget(
          host: '$prefix.$host',
          port: 5000,
        );
        if (!attempted.contains(target)) {
          targets.add(target);
          attempted.add(target);
        }
      }

      final List<bool> results = await Future.wait(
        targets.map(
          (ServerTarget target) => _probe(
            client,
            target,
            timeout: _scanTimeout,
          ),
        ),
      );

      for (int i = 0; i < results.length; i++) {
        if (results[i]) {
          return targets[i];
        }
      }
    }

    return null;
  }

  Future<bool> _probe(
    http.Client client,
    ServerTarget target, {
    required Duration timeout,
  }) async {
    try {
      final http.Response response = await client
          .get(Uri.parse(target.healthUrl))
          .timeout(timeout);

      if (response.statusCode != 200) {
        return false;
      }

      final dynamic body = jsonDecode(response.body);
      if (body is! Map) return false;

      final String service =
          body['service']?.toString().trim() ?? '';
      final String status =
          body['status']?.toString().trim().toLowerCase() ?? '';

      return service == 'QuanAnBackend' && status == 'ok';
    } catch (_) {
      return false;
    }
  }

  String? _privateIpv4PrefixForHost(String host) {
    final List<String> parts = host.trim().split('.');
    if (parts.length != 4) return null;

    final List<int?> parsed =
        parts.map(int.tryParse).toList();
    if (parsed.any((int? value) =>
        value == null || value < 0 || value > 255)) {
      return null;
    }

    final int first = parsed[0]!;
    final int second = parsed[1]!;
    final bool isPrivate =
        first == 10 ||
        (first == 172 && second >= 16 && second <= 31) ||
        (first == 192 && second == 168);

    if (!isPrivate) return null;

    return '${parsed[0]}.${parsed[1]}.${parsed[2]}';
  }

  bool _isWifiInterface(NetworkInterface interface) {
    if (!Platform.isAndroid) {
      return true;
    }

    final String name = interface.name.toLowerCase();
    return name.contains('wlan') ||
        name.contains('wifi') ||
        name.contains('wi-fi');
  }

  Future<List<String>> _wifiIpv4Prefixes() async {
    final Set<String> prefixes = <String>{};

    try {
      final List<NetworkInterface> interfaces =
          await NetworkInterface.list(
        type: InternetAddressType.IPv4,
        includeLoopback: false,
        includeLinkLocal: false,
      );

      for (final NetworkInterface interface in interfaces) {
        // Trên Android chỉ dùng interface Wi-Fi. Không lấy IP của 4G/5G
        // (thường là rmnet/ccmni), nên Mobile không thể dùng mạng di động
        // để vượt qua điều kiện "cùng Wi-Fi với máy chủ".
        if (!_isWifiInterface(interface)) {
          continue;
        }

        for (final InternetAddress address
            in interface.addresses) {
          final String? prefix =
              _privateIpv4PrefixForHost(address.address);
          if (prefix != null) {
            prefixes.add(prefix);
          }
        }
      }
    } catch (_) {
      // Không đọc được interface => coi như chưa xác nhận cùng Wi-Fi.
      // Người dùng phải kết nối đúng Wi-Fi rồi thử lại.
    }

    return prefixes.toList();
  }
}
