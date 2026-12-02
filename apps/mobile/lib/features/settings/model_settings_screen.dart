import 'dart:async';

import 'package:dio/dio.dart';
import 'package:flutter/material.dart';

import '../../json_maps.dart';
import '../../theme.dart';
import '../../ui/feature_kit.dart';
import '../../ui/jarvis_ui.dart';
import '../../ui/phosphor_icons.dart';
import 'codex_sign_in_card.dart';
import 'models/model_catalog.dart';
import 'models/model_slot_sheet.dart';

/// Model providers (keys and health) and the model chosen for each purpose: chat, fast tasks, voice, speech to
/// text, text to speech, realtime speech and embeddings.
class ModelSettingsScreen extends StatefulWidget {
  const ModelSettingsScreen({required this.http, super.key});

  final Dio http;

  @override
  State<ModelSettingsScreen> createState() => _ModelSettingsScreenState();
}

class _ModelSettingsScreenState extends State<ModelSettingsScreen> {
  late final ModelSettingsApi _api = ModelSettingsApi(widget.http);
  ModelSettingsData? _data;
  Map<String, dynamic>? _embeddingStatus;
  Map<String, dynamic>? _codex;
  String? _codexError;
  final Map<ModelSlot, ConnectionTest> _tests = {};
  final Set<ModelSlot> _testing = {};
  final Set<String> _checking = {};
  bool _loading = true;
  String? _error;
  String? _notice;
  int _revision = 0;

  @override
  void initState() {
    super.initState();
    unawaited(_load());
  }

  Future<void> _load() async {
    final revision = ++_revision;
    try {
      final data = await _api.load();
      if (!mounted || revision != _revision) return;
      setState(() {
        _data = data;
        _loading = false;
        _error = null;
      });
      unawaited(_loadEmbeddingStatus());
      unawaited(_loadCodex());
    } on DioException catch (error) {
      if (!mounted || revision != _revision) return;
      setState(() {
        _loading = false;
        _error =
            firstProblemMessage(error.response?.data) ??
            'Could not load model settings.';
      });
    }
  }

  /// Which embedding model serves memory search; best effort.
  Future<void> _loadEmbeddingStatus() async {
    try {
      final response = await widget.http.get<dynamic>(
        '/api/v1/settings/models/embedding',
      );
      if (mounted) setState(() => _embeddingStatus = jsonObject(response.data));
    } on DioException {
      // Older servers do not have this endpoint.
    }
  }

  static const _codexLoadError =
      'Could not load the models supported by the installed Codex CLI.';

  /// The Codex CLI version Jarvis manages; shown on the Codex row.
  Future<void> _loadCodex() async {
    try {
      final response = await widget.http.get<dynamic>(
        '/api/v1/settings/models/codex',
      );
      if (!mounted) return;
      final data = jsonObject(response.data);
      setState(() {
        _codex = data;
        _codexError = data == null
            ? _codexLoadError
            : asJsonString(data['error']);
      });
    } on DioException catch (error) {
      if (!mounted) return;
      setState(
        () => _codexError =
            firstProblemMessage(error.response?.data) ?? _codexLoadError,
      );
    }
  }

  Future<void> _openSlot(ModelSlot slot) async {
    final data = _data;
    if (data == null) return;
    final saved = await showModelSlotSheet(
      context,
      api: _api,
      data: data,
      slot: slot,
    );
    if (saved == null || !mounted) return;
    setState(() {
      _data = saved;
      _tests.remove(slot);
      _notice = '${slot.title} model saved.';
    });
    if (slot == ModelSlot.embedding) unawaited(_loadEmbeddingStatus());
  }

  Future<void> _test(ModelSlot slot) async {
    setState(() => _testing.add(slot));
    try {
      final result = await _api.test(slot);
      if (mounted) setState(() => _tests[slot] = result);
    } on DioException catch (error) {
      if (mounted) {
        setState(
          () => _tests[slot] = ConnectionTest(
            ok: false,
            error:
                firstProblemMessage(error.response?.data) ??
                'The test could not run.',
          ),
        );
      }
    } finally {
      if (mounted) setState(() => _testing.remove(slot));
    }
  }

  Future<void> _check(ProviderStatus provider) async {
    setState(() => _checking.add(provider.id));
    try {
      await _api.checkHealth(provider.id);
      final data = await _api.load();
      if (mounted) setState(() => _data = data);
    } on DioException {
      // The row keeps its last known state.
    } finally {
      if (mounted) setState(() => _checking.remove(provider.id));
    }
  }

  Future<void> _addKey(ProviderStatus provider) async {
    final key = await showModalBottomSheet<String>(
      context: context,
      isScrollControlled: true,
      useSafeArea: true,
      showDragHandle: true,
      builder: (context) => _KeySheet(provider: provider),
    );
    if (key == null || !mounted) return;
    try {
      final data = await _api.saveKey(provider.id, key);
      if (!mounted) return;
      setState(() {
        _data = data;
        _notice = data.provider(provider.id)?.health == 'down'
            ? '${provider.name} key saved, but the provider did not accept it. Check the key.'
            : '${provider.name} key saved.';
      });
    } on DioException catch (error) {
      if (!mounted) return;
      setState(
        () => _error =
            firstProblemMessage(error.response?.data) ??
            'Could not save the ${provider.name} key.',
      );
    }
  }

  Future<void> _removeKey(ProviderStatus provider) async {
    final using = ModelSlot.values
        .where((slot) => _data?.assignments[slot]?.provider == provider.id)
        .map((slot) => slot.title.toLowerCase())
        .toList();
    final confirmed = await showJarvisConfirm(
      context,
      title: 'Remove the ${provider.name} key?',
      message: using.isEmpty
          ? 'Jarvis stops using ${provider.name}.'
          : 'These go back to their defaults: ${using.join(', ')}.',
      confirmLabel: 'Remove key',
      destructive: true,
    );
    if (!confirmed || !mounted) return;
    try {
      final data = await _api.removeKey(provider.id);
      if (mounted) {
        setState(() {
          _data = data;
          _notice = '${provider.name} key removed.';
        });
      }
    } on DioException catch (error) {
      if (!mounted) return;
      setState(
        () => _error =
            firstProblemMessage(error.response?.data) ??
            'Could not remove the ${provider.name} key.',
      );
    }
  }

  @override
  Widget build(BuildContext context) {
    final data = _data;
    return Scaffold(
      appBar: AppBar(title: const PageTitle('Models')),
      body: _loading
          ? const LoadingState()
          : data == null
          ? ErrorState(
              message: _error ?? 'Could not load model settings.',
              onRetry: _load,
            )
          : OrbRefresh(
              onRefresh: _load,
              child: ListView(
                padding: const EdgeInsets.fromLTRB(16, 4, 16, 40),
                children: [
                  ContentWidth(
                    child: Column(
                      crossAxisAlignment: CrossAxisAlignment.stretch,
                      children: [
                        if (_error != null)
                          InlineNotice(
                            message: _error!,
                            tone: NoticeTone.danger,
                            margin: const EdgeInsets.only(bottom: 8),
                          ),
                        if (_notice != null)
                          InlineNotice(
                            key: const Key('models-notice'),
                            message: _notice!,
                            tone: NoticeTone.success,
                            margin: const EdgeInsets.only(bottom: 8),
                          ),
                        const GroupLabel('Providers'),
                        for (final (index, provider) in data.providers.indexed)
                          _providerRow(provider, index),
                        if (data.assignments.values.any(
                          (a) => a.provider == 'codex',
                        )) ...[
                          CodexSignInCard(http: widget.http),
                          const SizedBox(height: 10),
                        ],
                        const GroupLabel('What each model does'),
                        for (final (index, slot) in ModelSlot.values.indexed)
                          _slotRow(data, slot, index),
                      ],
                    ),
                  ),
                ],
              ),
            ),
    );
  }

  Widget _providerRow(ProviderStatus provider, int index) {
    final colors = JarvisColors.of(context);
    final health = switch (provider.health) {
      'healthy' =>
        'Healthy${provider.latencyMs == null ? '' : ' · ${provider.latencyMs!.round()} ms'}',
      'degraded' => 'Slow or failing recently',
      'down' => provider.lastError ?? 'Not answering',
      _ => provider.usable ? 'Not checked yet' : 'Add a key to use its models',
    };
    final caption = [
      if (provider.preferred) 'Recommended',
      if (provider.id == 'codex')
        'ChatGPT account'
      else
        provider.keyConfigured ? 'Connected' : 'Not connected',
    ].join(' · ');
    final codex = provider.id == 'codex' ? _codexDetail() : null;
    return FeatureRow(
      key: Key('provider-${provider.id}'),
      trailing: codex?.$1,
      extra: codex?.$2,
      index: index,
      icon: provider.usable
          ? PhosphorIconsRegular.plugsConnected
          : PhosphorIconsRegular.plugs,
      badgeColor: provider.health == 'down' ? colors.danger : null,
      caption: caption,
      title: provider.name,
      subtitle: health,
      actions: [
        if (provider.needsKey && !provider.keyConfigured)
          PillAction(
            key: Key('add-key-${provider.id}'),
            label: 'Add key',
            icon: PhosphorIconsRegular.key,
            primary: provider.preferred,
            compact: true,
            onPressed: () => _addKey(provider),
          ),
        if (provider.usable)
          PillAction(
            key: Key('check-${provider.id}'),
            label: _checking.contains(provider.id) ? 'Checking…' : 'Check',
            compact: true,
            onPressed: _checking.contains(provider.id)
                ? null
                : () => _check(provider),
          ),
        if (provider.needsKey && provider.keyConfigured) ...[
          PillAction(
            label: 'Replace key',
            compact: true,
            onPressed: () => _addKey(provider),
          ),
          PillAction(
            key: Key('remove-key-${provider.id}'),
            label: 'Remove',
            compact: true,
            onPressed: () => _removeKey(provider),
          ),
        ],
      ],
    );
  }

  /// Jarvis owns the Codex version: it relies on that release's protocol, so there is nothing to choose here.
  (Widget?, Widget) _codexDetail() {
    final colors = JarvisColors.of(context);
    final codex = _codex;
    final installed = asJsonString(codex?['installedVersion']);
    final pinned = asJsonString(codex?['pinnedVersion']);
    final matches = asJsonBool(codex?['matchesPinnedVersion']);
    final String? detail;
    if (codex == null) {
      detail = null;
    } else if (pinned == null) {
      detail = installed == null
          ? 'Installed version unknown.'
          : 'Installed $installed.';
    } else if (matches) {
      detail = 'Jarvis keeps Codex at $pinned, the version it is tested with.';
    } else {
      detail =
          'Installed ${installed ?? 'version unknown'}. '
          'Jarvis switches to $pinned, the version it is tested with, when the server starts.';
    }
    return (
      pinned == null
          ? null
          : StatusPill(
              label: matches ? 'Managed by Jarvis' : 'Being updated',
              color: matches ? colors.success : colors.warning,
            ),
      Column(
        crossAxisAlignment: CrossAxisAlignment.start,
        children: [
          if (detail != null)
            Padding(
              padding: const EdgeInsets.only(top: 6),
              child: Text(
                detail,
                style: TextStyle(color: colors.inkSoft, height: 1.4),
              ),
            ),
          if (_codexError != null)
            InlineNotice(
              message: _codexError!,
              tone: NoticeTone.danger,
              margin: const EdgeInsets.only(top: 8),
            ),
        ],
      ),
    );
  }

  Widget _slotRow(ModelSettingsData data, ModelSlot slot, int index) {
    final assignment = data.assignments[slot];
    final effective = data.effective(slot);
    final providerName = assignment == null
        ? null
        : data.provider(assignment.provider)?.name ?? assignment.provider;
    final title = switch (assignment) {
      ModelAssignment(provider: 'codex', model: null) =>
        slot == ModelSlot.realtime ? 'Codex realtime' : 'Codex account default',
      ModelAssignment(:final model?) => model,
      _ => switch (slot) {
        ModelSlot.fast || ModelSlot.voice =>
          'Same as ${slot == ModelSlot.voice && data.assignments[ModelSlot.fast] != null ? 'fast tasks' : 'chat'}',
        ModelSlot.embedding => 'Server default',
        _ => 'Not set',
      },
    };
    final details = [
      if (effective?.reasoningEffort case final effort?) '$effort reasoning',
      if (assignment?.voice case final voice?) 'Voice $voice',
      if ((data.fallbacks[slot] ?? const []).isNotEmpty)
        '${data.fallbacks[slot]!.length} fallback${data.fallbacks[slot]!.length == 1 ? '' : 's'}',
      if (slot == ModelSlot.embedding) ?_embeddingLine(),
    ];
    final test = _tests[slot];
    return FeatureRow(
      key: Key('slot-${slot.id}'),
      index: index,
      icon: slot.icon,
      caption: providerName == null
          ? slot.title
          : '${slot.title} · $providerName',
      title: title,
      subtitle: details.isEmpty ? slot.description : details.join(' · '),
      quiet: assignment == null && slot != ModelSlot.primary,
      trailing: Icon(
        PhosphorIconsRegular.caretRight,
        color: JarvisColors.of(context).muted,
      ),
      onTap: () => _openSlot(slot),
      extra: test == null
          ? null
          : InlineNotice(
              key: Key('test-${slot.id}'),
              margin: const EdgeInsets.only(top: 8),
              tone: test.ok ? NoticeTone.success : NoticeTone.danger,
              message: test.ok
                  ? [
                      'Answered in ${test.latencyMs} ms',
                      if (test.firstByteMs != null)
                        'first output after ${test.firstByteMs} ms',
                      ?test.detail,
                    ].join(' · ')
                  : test.error ?? 'The model did not answer.',
            ),
      actions: [
        if (assignment != null ||
            slot.isLanguage ||
            slot == ModelSlot.embedding)
          PillAction(
            key: Key('test-slot-${slot.id}'),
            label: _testing.contains(slot) ? 'Testing…' : 'Test',
            compact: true,
            onPressed: _testing.contains(slot) ? null : () => _test(slot),
          ),
      ],
    );
  }

  String? _embeddingLine() {
    final status = _embeddingStatus;
    if (status == null) return null;
    final active = asJsonInt(status['activeMemories']);
    final embedded = asJsonInt(status['embeddedMemories']);
    if (status['reachable'] == false) return 'Not answering';
    return active == 0 ? null : '$embedded of $active memories indexed';
  }
}

class _KeySheet extends StatefulWidget {
  const _KeySheet({required this.provider});

  final ProviderStatus provider;

  @override
  State<_KeySheet> createState() => _KeySheetState();
}

class _KeySheetState extends State<_KeySheet> {
  final _key = TextEditingController();

  @override
  void dispose() {
    _key.dispose();
    super.dispose();
  }

  void _submit() {
    final value = _key.text.trim();
    if (value.isEmpty) return;
    Navigator.pop(context, value);
  }

  @override
  Widget build(BuildContext context) => Padding(
    padding: EdgeInsets.fromLTRB(
      20,
      0,
      20,
      24 + MediaQuery.viewInsetsOf(context).bottom,
    ),
    child: Column(
      mainAxisSize: MainAxisSize.min,
      crossAxisAlignment: CrossAxisAlignment.stretch,
      children: [
        Text(
          '${widget.provider.name} API key',
          style: Theme.of(context).textTheme.titleLarge,
        ),
        const SizedBox(height: 4),
        Text(
          'Stored encrypted on your Jarvis server and only sent to ${widget.provider.name}. It is never shown again.',
          style: TextStyle(color: JarvisColors.of(context).inkSoft),
        ),
        const SizedBox(height: 16),
        TextField(
          key: const Key('provider-key'),
          controller: _key,
          autofocus: true,
          obscureText: true,
          autocorrect: false,
          enableSuggestions: false,
          textInputAction: TextInputAction.done,
          onSubmitted: (_) => _submit(),
          decoration: const InputDecoration(labelText: 'API key'),
        ),
        const SizedBox(height: 16),
        Align(
          alignment: Alignment.centerRight,
          child: ValueListenableBuilder(
            valueListenable: _key,
            builder: (context, value, _) => PillAction(
              key: const Key('save-provider-key'),
              label: 'Save key',
              primary: true,
              onPressed: value.text.trim().isEmpty ? null : _submit,
            ),
          ),
        ),
      ],
    ),
  );
}
