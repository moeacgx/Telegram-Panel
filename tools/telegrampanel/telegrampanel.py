#!/usr/bin/env python3
"""通过面板的授权目录生成命令。只依赖 Python 标准库。"""

import argparse
import json
import math
import os
import re
import sys
import uuid
from http.client import HTTPException
from urllib.error import HTTPError, URLError
from urllib.parse import quote, urlencode, urlsplit
from urllib.request import HTTPRedirectHandler, Request, build_opener


class CliError(Exception):
    def __init__(self, message, code=2, status=None, error_code=None, details=None):
        super().__init__(message)
        self.code = code
        self.status = status
        self.error_code = error_code
        self.request_id = None
        self.details = details or {}

    def retry_hint(self):
        if not self.request_id:
            return ''
        if self.error_code == 'request_id_conflict':
            return '请核对原请求。确认要发起另一项操作后再使用新编号'
        if self.error_code in ('invalid_arguments', 'invalid_chat', 'chat_not_user', 'account_risk_confirm_required'):
            return '修改参数后请使用新的请求编号'
        if self.error_code in ('operation_failed', 'telegram_error', 'visibility_failed', 'telegram_rejected'):
            return '请求编号 {}，请先核对 Telegram 的实际结果'.format(self.request_id)
        if self.status is None or self.status >= 500 or self.error_code == 'outcome_unknown':
            return '结果待核对，请保持原参数并沿用 --request-id ' + self.request_id
        return '请求编号 ' + self.request_id


class Parser(argparse.ArgumentParser):
    def error(self, message):
        raise CliError(message)


class NoRedirect(HTTPRedirectHandler):
    def redirect_request(self, req, fp, code, msg, headers, newurl):
        # 令牌只能发送给用户配置的面板。
        return None


class Panel:
    def __init__(self):
        base = os.getenv('TGPANEL_URL', '').strip().rstrip('/')
        self.token = os.getenv('TGPANEL_TOKEN', '').strip()
        parts = urlsplit(base)
        if (parts.scheme not in ('http', 'https') or not parts.hostname or parts.username is not None
                or parts.query or parts.fragment or not self.token):
            raise CliError('请设置面板根地址 TGPANEL_URL 和访问令牌 TGPANEL_TOKEN')
        self.api = base if base.endswith('/api/v1') else base + '/api/v1'
        self.timeout = float(os.getenv('TGPANEL_TIMEOUT', '30'))
        if not math.isfinite(self.timeout) or self.timeout <= 0:
            raise CliError('TGPANEL_TIMEOUT 必须是正数')
        self.opener = build_opener(NoRedirect())

    def request(self, method, path, params):
        url = self.api + path
        headers = {'Authorization': 'Bearer ' + self.token, 'Accept': 'application/json'}
        body = None
        if method == 'POST':
            body = json.dumps(params, ensure_ascii=False).encode('utf-8')
            headers['Content-Type'] = 'application/json'
        elif params:
            url += '?' + urlencode({key: json.dumps(value, ensure_ascii=False) if isinstance(value, dict) else value
                                    for key, value in params.items()})
        request = Request(url, data=body, headers=headers, method=method)
        try:
            with self.opener.open(request, timeout=self.timeout) as response:
                return json.load(response)
        except HTTPError as exc:
            with exc:
                try:
                    payload = json.load(exc)
                except (ValueError, OSError, HTTPException):
                    payload = {}
            if not isinstance(payload, dict):
                payload = {}
            details = {key: payload[key] for key in ('retryable', 'retry_after', 'rule') if key in payload}
            raise CliError(payload.get('message') or '请检查面板地址和授权', 1, exc.code,
                           payload.get('error'), details) from exc
        except (URLError, OSError, HTTPException) as exc:
            raise CliError('连接面板失败，请检查地址和网络', 3) from exc
        except ValueError as exc:
            raise CliError('响应不是有效的 JSON，请检查面板地址', 1) from exc

    def invoke(self, operation, fields, account_ids):
        schema = operation['inputSchema']
        props = schema['properties']
        if 'account' in props and 'account' not in fields and len(account_ids) == 1:
            fields['account'] = account_ids[0]
        if 'account' in schema['required'] and 'account' not in fields:
            raise CliError('请用 --account 指定账号，可选 ID 为 ' + ', '.join(map(str, account_ids)))
        if operation['method'] == 'POST':
            fields.setdefault('request_id', str(uuid.uuid4()))
        unknown = fields.keys() - props.keys()
        if unknown:
            raise CliError('未知参数 ' + ', '.join(sorted(unknown)))
        for name in schema.get('required', []):
            if name not in fields:
                raise CliError('缺少参数 --' + name.replace('_', '-'))
        for name, value in fields.items():
            if type(value) is not TYPES[props[name]['type']]:
                raise CliError('参数类型错误 ' + name)

        def substitute(match):
            value = str(fields.pop(match.group(1)))
            if not value or value in ('.', '..') or '/' in value or '\\' in value:
                raise CliError('路径参数不合法')
            return quote(value, safe='')

        path = re.sub(r'\{(\w+)\}', substitute, operation['path'])
        try:
            return self.request(operation['method'], path, fields)
        except CliError as exc:
            exc.request_id = fields.get('request_id')
            raise


TYPES = {'string': str, 'integer': int, 'boolean': bool, 'object': dict, 'array': list}
# 高频命令兼容 tg 的位置参数，其他选项全部从服务端描述生成。
POSITIONAL = {
    'send': ('chat', 'text'), 'reply': ('chat', 'reply_to', 'text'),
    'hist': ('chat', 'limit'), 'new-channel': ('title',), 'new-group': ('title',),
}


def command_name(name):
    if name == 'telegram_history':
        return 'hist'
    return name[len('telegram_'):].replace('_', '-')


def make_parser(operations):
    parser = Parser(prog='telegrampanel', description='通过 TGPANEL_URL 和 TGPANEL_TOKEN 访问 Telegram Panel',
                    allow_abbrev=False)
    parser.add_argument('--json', action='store_true', help='输出 JSON')
    parser.add_argument('--account', type=int, help='账号 ID')
    parser.add_argument('--request-id', help='写操作请求编号')
    subs = parser.add_subparsers(dest='command', required=True)
    commands = {command_name(op['name']): op for op in operations}
    commands.setdefault('context', {'description': '查询令牌权限和命令目录'})
    if 'send' in commands:
        commands['reply'] = commands['send']
    commands['call'] = {'description': '通过工具名和 --args JSON 调用任意已授权操作'}
    for name, operation in commands.items():
        cmd = subs.add_parser(name, help=operation['description'], description=operation['description'],
                              argument_default=argparse.SUPPRESS, allow_abbrev=False)
        cmd.add_argument('--json', action='store_true', help='输出 JSON')
        cmd.add_argument('--args', default='{}', help='JSON 对象，参数名用下划线')
        cmd.set_defaults(operation=operation)
        if name == 'call':
            cmd.add_argument('tool', help='如 telegram_accounts')
            cmd.add_argument('--account', type=int)
            cmd.add_argument('--request-id')
            continue
        props = operation.get('inputSchema', {}).get('properties', {})
        for field in POSITIONAL.get(name, ()):
            cmd.add_argument(field, nargs='*' if field == 'text' else '?', type=TYPES[props[field]['type']],
                             default=None, help=props[field]['description'])
        for field, spec in props.items():
            if field in POSITIONAL.get(name, ()):
                continue
            option = '--' + field.replace('_', '-')
            if spec['type'] == 'boolean':
                flags = ['-u', option] if field == 'unread_only' else [option]
                cmd.add_argument(*flags, dest=field, action='store_true', help=spec['description'])
                cmd.add_argument('--no-' + option[2:], dest=field, action='store_false')
            else:
                field_type = json.loads if spec['type'] in ('object', 'array') else TYPES[spec['type']]
                cmd.add_argument(option, type=field_type, help=spec['description'])
    return parser


def run(argv):
    if not argv or argv in (['-h'], ['--help']):
        if not os.getenv('TGPANEL_URL') or not os.getenv('TGPANEL_TOKEN'):
            print('用法  telegrampanel <命令> [参数] [--json]\n'
                  '常用命令  context, accounts, me, chats, hist, send, reply, new-channel, channel-groups\n'
                  '设置 TGPANEL_URL 和 TGPANEL_TOKEN 后使用 --help 查看已授权命令和参数。')
            return
    panel = Panel()
    # 明确查询精简摘要时无需为生成子命令下载整个操作目录。
    if [arg for arg in argv if arg != '--json'] == ['context', '--compact']:
        result = panel.request('GET', '/context', {'compact': True})
        print_result(result, panel.token, '--json' in argv)
        return
    context = panel.request('GET', '/context', {})
    operations = context['operations']
    options = vars(make_parser(operations).parse_args(argv or ['--help']))
    command = options.pop('command')
    operation = options.pop('operation')
    as_json = options.pop('json')
    fields = json.loads(options.pop('args'))
    if not isinstance(fields, dict):
        raise CliError('--args 必须为 JSON 对象')
    if command == 'call':
        name = options.pop('tool')
        operation = next((op for op in operations if op['name'] == name), None)
        if not operation:
            raise CliError('工具不存在或未授权')
    if command == 'reply' and not (options.get('reply_to') or fields.get('reply_to')):
        raise CliError('回复消息需要提供消息 ID')
    if command in ('send', 'reply'):
        if options.get('text'):
            options['text'] = ' '.join(options['text'])
        else:
            options.pop('text', None)
    fields.update({key: value for key, value in options.items() if value is not None})
    if command == 'context' and not fields:
        result = context
    else:
        result = panel.invoke(operation, fields, context['account_ids'])
    print_result(result, panel.token, as_json)


def print_result(result, token, as_json):
    print(json.dumps(result, ensure_ascii=False, indent=None if as_json else 2).replace(token, '***'))


def main(argv=None):
    argv = sys.argv[1:] if argv is None else argv
    for stream in (sys.stdout, sys.stderr):
        if hasattr(stream, 'reconfigure'):
            stream.reconfigure(encoding='utf-8')
    try:
        run(argv)
        return 0
    except KeyboardInterrupt:
        return 130
    except (CliError, ValueError, TypeError, KeyError) as exc:
        error = exc if isinstance(exc, CliError) else CliError('请核对 JSON、面板版本和配置参数')
        message = str(error)
        if error.status:
            message = 'HTTP {}  {}'.format(error.status, message)
        hint = error.retry_hint()
        if hint:
            message += '  ' + hint
        if '--json' in argv:
            message = json.dumps({'error': message, 'error_code': error.error_code, 'status': error.status,
                                  'request_id': error.request_id, **error.details}, ensure_ascii=False)
        token = os.getenv('TGPANEL_TOKEN', '').strip()
        print(message.replace(token, '***') if token else message, file=sys.stderr)
        return error.code


if __name__ == '__main__':
    sys.exit(main())
