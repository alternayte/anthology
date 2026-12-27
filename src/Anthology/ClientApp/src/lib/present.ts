import invariant from "tiny-invariant"

export function present<T>(value: T, name: string): NonNullable<T> {
  invariant(value != null, `${name} is required`)
  return value
}
