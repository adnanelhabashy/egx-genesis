import { describe, expect, test } from 'vitest'
import { evaluateRule } from './evaluator'
import { tagFormData } from './formData'

describe('Localised Text tagging', () => {
  test('Rules_tagging sees key.ar and key.en while the record keeps one field', () => {
    const record = { title: { ar: 'قرار جديد', en: 'New decision' } }

    const { data: tagged, errors } = tagFormData([{ key: 'title', type: 'localisedText' }], record)

    expect(errors).toEqual([])
    expect(tagged['title.ar']).toEqual({ t: 'string', v: 'قرار جديد' })
    expect(tagged['title.en']).toEqual({ t: 'string', v: 'New decision' })
    expect(tagged.title).toBeUndefined()
    expect(record).toEqual({ title: { ar: 'قرار جديد', en: 'New decision' } })
    // An expression reads either language through the flat tagged key.
    const read = evaluateRule({ field: 'title.en' }, tagged)
    if (!read.ok) throw new Error(read.code)
    expect(read.value).toEqual({ t: 'string', v: 'New decision' })
  })

  test('a missing or empty language is tagged like a text field', () => {
    const { data: tagged } = tagFormData([{ key: 'title', type: 'localisedText' }],
      { title: { ar: 'قرار جديد', en: '' } })

    expect(tagged['title.en']).toEqual({ t: 'string', v: '' })
    expect(tagged['title.ar']).toEqual({ t: 'string', v: 'قرار جديد' })

    const { data: missing } = tagFormData([{ key: 'title', type: 'localisedText' }], {})
    expect(missing['title.ar']).toEqual({ t: 'null' })
    expect(missing['title.en']).toEqual({ t: 'null' })
  })
})
