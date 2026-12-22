import Decimal from 'decimal.js'
import { asDecimal, registerRuleFunction } from './evaluator'

// Trusted Rule function plugin (#237): the .NET side is EgxGenesis.Plugins/RuleFunctionAdapter.cs.
registerRuleFunction('egx_money_round', 1, (v) => ({
  t: 'decimal',
  v: asDecimal(v[0]).toDecimalPlaces(2, Decimal.ROUND_HALF_EVEN),
}))
