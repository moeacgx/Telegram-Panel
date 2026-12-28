import assert from 'node:assert/strict'
import { readFile } from 'node:fs/promises'
import test from 'node:test'
import ts from 'typescript'

const source = await readFile(new URL('../src/utils/listLayout.ts', import.meta.url), 'utf8')
const { outputText } = ts.transpileModule(source, {
  compilerOptions: { target: ts.ScriptTarget.ES2020, module: ts.ModuleKind.ESNext },
})
const { fitListColumns } = await import('data:text/javascript,' + encodeURIComponent(outputText))

const columns = [
  { key: 'number', width: 68, priority: 9 },
  { key: 'identity', width: 200, priority: 0 },
  { key: 'proxy', width: 152, priority: 2 },
  { key: 'status', width: 104, priority: 1 },
  { key: 'time', width: 158, priority: 8 },
]
const keys = fields => fields.map(field => field.key)

test('窄屏优先保留身份和状态，放宽后恢复原列顺序', () => {
  const narrow = fitListColumns(columns, 286)
  assert.deepEqual(keys(narrow.visible), ['identity', 'status'])
  assert.deepEqual(keys(narrow.folded), ['number', 'proxy', 'time'])
  const wide = fitListColumns(columns, 810)
  assert.deepEqual(keys(wide.visible), ['number', 'identity', 'proxy', 'status', 'time'])
  assert.deepEqual(wide.folded, [])
})

test('自选列在宽度临界点不遗漏、不重复，也不侵占操作列空间', () => {
  for (const fields of [columns, columns.slice(1, 4), columns.slice(2, 3), []]) {
    for (const width of [256, 286, 320, 390, 599, 600, 609.5, 809, 810, 1536]) {
      const { visible, folded, selectionWidth, expandWidth, actionWidth } = fitListColumns(fields, width)
      assert.deepEqual(keys([...visible, ...folded]).sort(), keys(fields).sort())
      const controls = selectionWidth + actionWidth + (folded.length ? expandWidth : 0)
      const used = visible.reduce((sum, field) => sum + field.width, controls)
      assert.ok(used <= width, '列表总宽 ' + used + ' 超出可用宽度 ' + width)
    }
  }
})
