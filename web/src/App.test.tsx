import { render, screen } from '@testing-library/react'
import { expect, test } from 'vitest'
import App from './App'

test('renders the platform name', () => {
  render(<App />)
  expect(screen.getByRole('heading', { name: 'EGX Genesis' })).toBeTruthy()
})
